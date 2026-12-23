using System.Windows;
using System.Windows.Media;
using Portico.Windows.Themes;
using Wpf.Ui.Controls;

namespace Portico.Windows.Dialogs;

public partial class ConfirmDialog : FluentWindow
{
    public ConfirmDialog(string title, string message, string confirmLabel = "确定", bool isConfirm = true, bool isDestructive = false)
    {
        InitializeComponent();
        Title = title;
        DlgTitleBar.Title = title;
        TxtMessage.Text = message;
        BtnConfirm.Content = confirmLabel;
        BtnCancel.Visibility = isConfirm ? Visibility.Visible : Visibility.Collapsed;

        if (isDestructive)
        {
            HeaderIcon.Symbol = SymbolRegular.Warning20;
            HeaderIcon.SetResourceReference(System.Windows.Controls.Control.ForegroundProperty, "BadgeDangerFgBrush");
            BtnConfirm.Appearance = ControlAppearance.Danger;
            BtnConfirm.Foreground = Brushes.White;
        }
        else if (!isConfirm)
        {
            HeaderIcon.Symbol = SymbolRegular.Info20;
            HeaderIcon.SetResourceReference(System.Windows.Controls.Control.ForegroundProperty, "NavAccentBarBrush");
        }
        else
        {
            HeaderIcon.Symbol = SymbolRegular.QuestionCircle20;
            HeaderIcon.SetResourceReference(System.Windows.Controls.Control.ForegroundProperty, "NavAccentBarBrush");
        }

        Loaded += (_, _) => ThemeManager.ApplyWindowChrome(this, ThemeManager.Current);
    }

    private void OnConfirmClick(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
        Close();
    }

    public static bool ShowConfirm(Window? owner, string title, string message, string confirmLabel = "确定", bool isDestructive = false)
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
