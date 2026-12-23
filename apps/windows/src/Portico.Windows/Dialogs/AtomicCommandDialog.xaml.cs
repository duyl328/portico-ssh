using System.Windows;
using System.Windows.Controls;
using Portico.Windows.Models;
using Portico.Windows.Themes;
using Wpf.Ui.Controls;

namespace Portico.Windows.Dialogs;

public partial class AtomicCommandDialog : FluentWindow
{
    public string CommandName => NameBox.Text.Trim();
    public string CommandTemplate => TemplateBox.Text.Trim();
    public string CommandDescription => DescBox.Text.Trim();
    public string RiskLevel => (RiskCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "read_only";

    public AtomicCommandDialog(AtomicCommandItem? existing = null)
    {
        InitializeComponent();
        if (existing is not null)
        {
            DlgTitleBar.Title = $"编辑原子指令 · {existing.Name}";
            BtnSave.Content = "更新指令";
            NameBox.Text = existing.Name;
            TemplateBox.Text = existing.CommandTemplate;
            DescBox.Text = existing.Description;
            foreach (ComboBoxItem item in RiskCombo.Items)
            {
                if (string.Equals(item.Tag as string, existing.RiskLevel, StringComparison.OrdinalIgnoreCase))
                {
                    RiskCombo.SelectedItem = item;
                    break;
                }
            }
        }

        Loaded += (_, _) =>
        {
            ThemeManager.ApplyWindowChrome(this, ThemeManager.Current);
            NameBox.Focus();
            NameBox.SelectAll();
        };
    }

    public static AtomicCommandDialog ForSuggestion(CommandSuggestionItem suggestion)
    {
        string defaultDesc = !string.IsNullOrWhiteSpace(suggestion.Description)
            ? suggestion.Description.Trim()
            : $"固化自 {suggestion.DisplayHost}（成功 {suggestion.SuccessCount} 次{(suggestion.PreventedRetries > 0 ? $" · 曾重试 {suggestion.PreventedRetries} 次" : "")}）";
        var draft = new AtomicCommandItem
        {
            Name = suggestion.SuggestedName,
            CommandTemplate = suggestion.SkeletonTemplate,
            Description = defaultDesc,
            RiskLevel = string.Equals(suggestion.InferredRisk, "high_risk", StringComparison.OrdinalIgnoreCase)
                ? "high_risk"
                : "controlled"
        };
        var dlg = new AtomicCommandDialog(draft);
        dlg.DlgTitleBar.Title = "确认固化为原子指令";
        dlg.BtnSave.Content = "确认入库";
        return dlg;
    }

    private void OnSaveClick(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(CommandName))
        {
            TxtError.Text = "请输入原子指令名称。";
            TxtError.Visibility = Visibility.Visible;
            NameBox.Focus();
            return;
        }
        if (string.IsNullOrWhiteSpace(CommandTemplate))
        {
            TxtError.Text = "请输入 Shell 命令模板。";
            TxtError.Visibility = Visibility.Visible;
            TemplateBox.Focus();
            return;
        }
        DialogResult = true;
    }
}
