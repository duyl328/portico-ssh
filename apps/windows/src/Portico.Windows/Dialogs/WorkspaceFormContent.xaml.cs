using System.Windows;
using System.Windows.Controls;

namespace Portico.Windows.Dialogs;

public sealed record WorkspaceFormResult(string Name, string RootPath);

/// <summary>
/// Reusable Fluent 2 form body for registering a remote host workspace, shared between
/// native <see cref="Wpf.Ui.Controls.ContentDialog"/> and <see cref="WorkspaceFormDialog"/>.
/// </summary>
public partial class WorkspaceFormContent : UserControl
{
    public string WorkspaceName => NameBox.Text.Trim();
    public string WorkspaceRoot => RootPathBox.Text.Trim();

    public WorkspaceFormContent(string? defaultName = null, string? defaultRoot = null)
    {
        InitializeComponent();
        if (!string.IsNullOrWhiteSpace(defaultName))
            NameBox.Text = defaultName;
        if (!string.IsNullOrWhiteSpace(defaultRoot))
            RootPathBox.Text = defaultRoot;
    }

    public void FocusPrimaryInput()
    {
        NameBox.Focus();
        NameBox.SelectAll();
    }

    public bool TryValidate(out string? errorMessage)
    {
        if (string.IsNullOrWhiteSpace(WorkspaceName))
        {
            errorMessage = "请输入工作区名称。";
            ShowValidation(errorMessage);
            NameBox.Focus();
            return false;
        }
        if (string.IsNullOrWhiteSpace(WorkspaceRoot))
        {
            errorMessage = "请输入远端项目根目录路径。";
            ShowValidation(errorMessage);
            RootPathBox.Focus();
            return false;
        }

        errorMessage = null;
        ShowValidation(null);
        return true;
    }

    public WorkspaceFormResult ToResult() => new(WorkspaceName, WorkspaceRoot);

    private void ShowValidation(string? message)
    {
        bool open = !string.IsNullOrWhiteSpace(message);
        ValidationInfoBar.Message = message ?? string.Empty;
        ValidationInfoBar.IsOpen = open;
        ValidationInfoBar.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnInputTextChanged(object sender, TextChangedEventArgs e)
    {
        if (ValidationInfoBar.IsOpen)
            ShowValidation(null);
    }
}
