using System.Windows;
using System.Windows.Input;
using Portico.Windows.Themes;

namespace Portico.Windows.Dialogs;

public partial class TextPromptDialog : Wpf.Ui.Controls.FluentWindow
{
    public string Value => InputBox.Text;

    public TextPromptDialog(string title, string prompt, string initial = "")
    {
        InitializeComponent();
        Title = title;
        DlgTitleBar.Title = title;
        TxtPrompt.Text = prompt;
        InputBox.Text = initial;
        Loaded += (_, _) =>
        {
            ThemeManager.ApplyWindowChrome(this, ThemeManager.Current);
            InputBox.Focus();
            InputBox.SelectAll();
        };
    }

    private void OnHeaderDragMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed)
            DragMove();
    }

    private void OnOkClick(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
        Close();
    }
}
