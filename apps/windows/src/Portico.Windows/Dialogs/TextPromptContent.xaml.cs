using System.Windows;
using System.Windows.Controls;

namespace Portico.Windows.Dialogs;

/// <summary>
/// Reusable Fluent 2 single-field text or secret prompt body shared between native
/// <see cref="Wpf.Ui.Controls.ContentDialog"/> and <see cref="TextPromptDialog"/>.
/// </summary>
public partial class TextPromptContent : UserControl
{
    private readonly bool _isSecret;
    private readonly bool _requireNonEmpty;

    public string Value => _isSecret ? SecretBox.Password : InputBox.Text;

    public TextPromptContent(
        string prompt,
        string initial = "",
        bool isSecret = false,
        bool requireNonEmpty = false,
        string? placeholder = null)
    {
        InitializeComponent();
        _isSecret = isSecret;
        _requireNonEmpty = requireNonEmpty;

        TxtPrompt.Text = prompt;
        if (_isSecret)
        {
            InputBox.Visibility = Visibility.Collapsed;
            SecretBox.Visibility = Visibility.Visible;
            if (!string.IsNullOrEmpty(placeholder))
                SecretBox.PlaceholderText = placeholder;
            if (!string.IsNullOrEmpty(initial))
                SecretBox.Password = initial;
        }
        else
        {
            InputBox.Visibility = Visibility.Visible;
            SecretBox.Visibility = Visibility.Collapsed;
            if (!string.IsNullOrEmpty(placeholder))
                InputBox.PlaceholderText = placeholder;
            InputBox.Text = initial;
        }
    }

    public void FocusPrimaryInput()
    {
        if (_isSecret)
        {
            SecretBox.Focus();
            return;
        }

        InputBox.Focus();
        InputBox.SelectAll();
    }

    public bool TryValidate(out string? errorMessage)
    {
        if (_requireNonEmpty && string.IsNullOrWhiteSpace(Value))
        {
            errorMessage = _isSecret ? "请输入有效密码。" : "请输入内容后再继续。";
            ShowValidation(errorMessage);
            FocusPrimaryInput();
            return false;
        }

        errorMessage = null;
        ShowValidation(null);
        return true;
    }

    public void ClearSensitiveInput()
    {
        if (_isSecret)
            SecretBox.Clear();
    }

    private void ShowValidation(string? message)
    {
        bool open = !string.IsNullOrWhiteSpace(message);
        ValidationInfoBar.Message = message ?? string.Empty;
        ValidationInfoBar.IsOpen = open;
        ValidationInfoBar.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnTextInputChanged(object sender, TextChangedEventArgs e)
    {
        if (ValidationInfoBar.IsOpen)
            ShowValidation(null);
    }

    private void OnSecretInputChanged(object sender, RoutedEventArgs e)
    {
        if (ValidationInfoBar.IsOpen)
            ShowValidation(null);
    }
}
