using System.Windows;
using Portico.Windows.Themes;

namespace Portico.Windows.Dialogs;

public partial class TextPromptDialog : Window
{
    public string Value => InputBox.Text;

    public TextPromptDialog(string title, string prompt, string initial = "")
    {
        InitializeComponent();
        Title = title;
        TxtPrompt.Text = prompt;
        InputBox.Text = initial;
        Loaded += (_, _) =>
        {
            ThemeManager.ApplyWindowChrome(this, ThemeManager.Current);
            InputBox.Focus();
            InputBox.SelectAll();
        };
    }

    private void OnOkClick(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
        Close();
    }
}
