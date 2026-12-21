using System.Windows;
using Portico.Windows.Models;
using Portico.Windows.Themes;

namespace Portico.Windows.Dialogs;

public partial class CrossHostTransferDialog : Window
{
    private readonly List<HostItem> _targets;

    public HostItem? SelectedTarget { get; private set; }
    public string TargetDir => string.IsNullOrWhiteSpace(TargetDirBox.Text) ? "." : TargetDirBox.Text.Trim();
    public bool DirectPreferred => ChkDirect.IsChecked == true;

    public CrossHostTransferDialog(HostItem sourceHost, string sourcePath, List<HostItem> allHosts)
    {
        InitializeComponent();
        SourceBox.Text = $"{sourceHost.Name}:{sourcePath}";
        _targets = allHosts.Where(h => h.Id != sourceHost.Id).ToList();
        foreach (var h in _targets)
            TargetHostCombo.Items.Add($"{h.Name} ({h.Username}@{DisplayFormatters.PrimaryEndpointLabel(h)})");
        if (TargetHostCombo.Items.Count > 0)
            TargetHostCombo.SelectedIndex = 0;

        Loaded += (_, _) => ThemeManager.ApplyWindowChrome(this, ThemeManager.Current);
    }

    private void OnOkClick(object sender, RoutedEventArgs e)
    {
        if (TargetHostCombo.SelectedIndex < 0 || TargetHostCombo.SelectedIndex >= _targets.Count)
        {
            MessageBox.Show("Select a target host.", "Cross-Host Transfer");
            return;
        }
        SelectedTarget = _targets[TargetHostCombo.SelectedIndex];
        DialogResult = true;
        Close();
    }
}
