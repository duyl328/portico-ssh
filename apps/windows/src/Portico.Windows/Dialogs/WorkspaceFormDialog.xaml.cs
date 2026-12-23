using System.Windows;
using Portico.Windows.Themes;
using Wpf.Ui.Controls;

namespace Portico.Windows.Dialogs;

public partial class WorkspaceFormDialog : FluentWindow
{
    public string WorkspaceName => NameBox.Text.Trim();
    public string WorkspaceRoot => RootPathBox.Text.Trim();

    public WorkspaceFormDialog(string? hostName = null, string? defaultName = null, string? defaultRoot = null)
    {
        InitializeComponent();
        if (!string.IsNullOrWhiteSpace(hostName))
            DlgTitleBar.Title = $"登记工作区 · {hostName}";
        if (!string.IsNullOrWhiteSpace(defaultName))
            NameBox.Text = defaultName;
        if (!string.IsNullOrWhiteSpace(defaultRoot))
            RootPathBox.Text = defaultRoot;

        Loaded += (_, _) =>
        {
            ThemeManager.ApplyWindowChrome(this, ThemeManager.Current);
            NameBox.Focus();
            NameBox.SelectAll();
        };
    }

    private void OnSaveClick(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(WorkspaceName))
        {
            TxtError.Text = "请输入工作区名称。";
            TxtError.Visibility = Visibility.Visible;
            NameBox.Focus();
            return;
        }
        if (string.IsNullOrWhiteSpace(WorkspaceRoot))
        {
            TxtError.Text = "请输入远端项目根目录路径。";
            TxtError.Visibility = Visibility.Visible;
            RootPathBox.Focus();
            return;
        }
        DialogResult = true;
    }
}
