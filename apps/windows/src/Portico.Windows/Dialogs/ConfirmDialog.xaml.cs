using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using Portico.Windows.Themes;

namespace Portico.Windows.Dialogs;

public partial class ConfirmDialog : Wpf.Ui.Controls.FluentWindow
{
    public ConfirmDialog(string title, string message, string confirmLabel = "确定", bool isConfirm = true, bool isDestructive = false)
    {
        InitializeComponent();
        Title = title;
        TxtTitle.Text = title;
        TxtMessage.Text = message;
        BtnConfirm.Content = confirmLabel;
        BtnCancel.Visibility = isConfirm ? Visibility.Visible : Visibility.Collapsed;

        if (isDestructive)
        {
            HeaderIcon.Foreground = (Brush)FindResource("DangerBrush");
            BtnConfirm.Style = (Style)FindResource("DangerButton");
        }
        else if (!isConfirm)
        {
            HeaderIcon.Foreground = (Brush)FindResource("TextSecondaryBrush");
        }

        Loaded += (_, _) => ThemeManager.ApplyWindowChrome(this, ThemeManager.Current);
    }

    private void OnHeaderDragMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed)
            DragMove();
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
