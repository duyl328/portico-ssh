using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Portico.Windows.Services;
using Portico.Windows.Themes;
using WpfUi = Wpf.Ui.Controls;

namespace Portico.Windows.Dialogs;

/// <summary>
/// Fluent 2 confirmation and notice dialog supporting both native <see cref="WpfUi.ContentDialog"/>
/// presentation through <see cref="IFluentDialogService"/> and backward-compatible synchronous window calls.
/// </summary>
public partial class ConfirmDialog : WpfUi.FluentWindow
{
    public ConfirmDialog(
        string title,
        string message,
        string confirmLabel = "确定",
        bool isConfirm = true,
        bool isDestructive = false)
    {
        InitializeComponent();
        Title = title;
        DlgTitleBar.Title = title;
        TxtMessage.Text = message;
        BtnConfirm.Content = confirmLabel;
        BtnCancel.Visibility = isConfirm ? Visibility.Visible : Visibility.Collapsed;

        if (isDestructive)
        {
            HeaderIcon.Symbol = WpfUi.SymbolRegular.Warning20;
            HeaderIcon.SetResourceReference(Control.ForegroundProperty, "StatusDangerBrush");
            BtnConfirm.Appearance = WpfUi.ControlAppearance.Danger;
            BtnConfirm.IsDefault = !isConfirm;
            BtnCancel.IsDefault = isConfirm;
        }
        else if (!isConfirm)
        {
            HeaderIcon.Symbol = WpfUi.SymbolRegular.Info20;
            HeaderIcon.SetResourceReference(Control.ForegroundProperty, "AccentFillColorDefaultBrush");
            BtnConfirm.Appearance = WpfUi.ControlAppearance.Primary;
            BtnConfirm.IsDefault = true;
        }
        else
        {
            HeaderIcon.Symbol = WpfUi.SymbolRegular.QuestionCircle20;
            HeaderIcon.SetResourceReference(Control.ForegroundProperty, "AccentFillColorDefaultBrush");
            BtnConfirm.Appearance = WpfUi.ControlAppearance.Primary;
            BtnConfirm.IsDefault = true;
        }

        Loaded += (_, _) => ThemeManager.ApplyWindowChrome(this, ThemeManager.Current);
    }

    /// <summary>
    /// Creates a native WPF-UI 4.3.0 Fluent 2 <see cref="WpfUi.ContentDialog"/> configured with
    /// semantic iconography, locked Type Ramp body copy, and standard Fluent 2 footer buttons.
    /// </summary>
    public static WpfUi.ContentDialog CreateContentDialog(
        string title,
        string message,
        string confirmLabel = "确定",
        bool isConfirm = true,
        bool isDestructive = false,
        string cancelLabel = "取消")
    {
        var body = BuildContentDialogBody(message, isConfirm, isDestructive);

        if (!isConfirm)
        {
            return new WpfUi.ContentDialog
            {
                Title = title,
                Content = body,
                PrimaryButtonText = string.Empty,
                SecondaryButtonText = string.Empty,
                CloseButtonText = confirmLabel,
                CloseButtonAppearance = WpfUi.ControlAppearance.Primary,
                DefaultButton = WpfUi.ContentDialogButton.Close,
                IsFooterVisible = true,
                DialogMaxWidth = 440
            };
        }

        return new WpfUi.ContentDialog
        {
            Title = title,
            Content = body,
            PrimaryButtonText = confirmLabel,
            SecondaryButtonText = string.Empty,
            CloseButtonText = cancelLabel,
            PrimaryButtonAppearance = isDestructive
                ? WpfUi.ControlAppearance.Danger
                : WpfUi.ControlAppearance.Primary,
            CloseButtonAppearance = WpfUi.ControlAppearance.Secondary,
            DefaultButton = isDestructive
                ? WpfUi.ContentDialogButton.Close
                : WpfUi.ContentDialogButton.Primary,
            IsFooterVisible = true,
            DialogMaxWidth = 440
        };
    }

    /// <summary>
    /// Presents a native Fluent 2 confirmation <see cref="WpfUi.ContentDialog"/> through <see cref="IFluentDialogService"/>.
    /// </summary>
    public static async Task<bool> ShowConfirmAsync(
        IFluentDialogService dialogService,
        string title,
        string message,
        string confirmLabel = "确定",
        string cancelLabel = "取消",
        bool isDestructive = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dialogService);
        var dialog = CreateContentDialog(title, message, confirmLabel, isConfirm: true, isDestructive: isDestructive, cancelLabel: cancelLabel);
        var result = await dialogService.ShowDialogAsync(dialog, allowEscapeCancel: true, cancellationToken).ConfigureAwait(false);
        return result == WpfUi.ContentDialogResult.Primary;
    }

    /// <summary>
    /// Presents a native Fluent 2 informational <see cref="WpfUi.ContentDialog"/> through <see cref="IFluentDialogService"/>.
    /// </summary>
    public static async Task ShowInfoAsync(
        IFluentDialogService dialogService,
        string title,
        string message,
        string okLabel = "知道了",
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dialogService);
        var dialog = CreateContentDialog(title, message, okLabel, isConfirm: false, isDestructive: false);
        await dialogService.ShowDialogAsync(dialog, allowEscapeCancel: true, cancellationToken).ConfigureAwait(false);
    }

    internal static FrameworkElement BuildContentDialogBody(string message, bool isConfirm, bool isDestructive)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var icon = new WpfUi.SymbolIcon
        {
            Symbol = isDestructive
                ? WpfUi.SymbolRegular.Warning20
                : isConfirm
                    ? WpfUi.SymbolRegular.QuestionCircle20
                    : WpfUi.SymbolRegular.Info20,
            FontSize = 20,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 2, 12, 0)
        };
        icon.SetResourceReference(
            Control.ForegroundProperty,
            isDestructive ? "StatusDangerBrush" : "AccentFillColorDefaultBrush");

        var text = new TextBlock
        {
            Text = message,
            FontSize = 14,
            LineHeight = 22,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center
        };
        text.SetResourceReference(FrameworkElement.StyleProperty, "FluentBodyStyle");
        AutomationProperties.SetAutomationId(text, "ConfirmDialogMessage");

        Grid.SetColumn(icon, 0);
        Grid.SetColumn(text, 1);
        grid.Children.Add(icon);
        grid.Children.Add(text);
        return grid;
    }

    private void OnConfirmClick(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
        Close();
    }

    public static bool ShowConfirm(
        Window? owner,
        string title,
        string message,
        string confirmLabel = "确定",
        bool isDestructive = false)
    {
        var dlg = new ConfirmDialog(title, message, confirmLabel, isConfirm: true, isDestructive: isDestructive);
        if (owner is not null) dlg.Owner = owner;
        else dlg.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        return dlg.ShowDialog() == true;
    }

    public static void ShowInfo(Window? owner, string title, string message, string okLabel = "知道了")
    {
        var dlg = new ConfirmDialog(title, message, okLabel, isConfirm: false, isDestructive: false);
        if (owner is not null) dlg.Owner = owner;
        else dlg.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        dlg.ShowDialog();
    }
}
