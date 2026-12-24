using System.Windows;
using System.Windows.Controls;
using Portico.Windows.Models;
using WpfUi = Wpf.Ui.Controls;

namespace Portico.Windows.Dialogs;

public sealed record CrossHostTransferResult(HostItem TargetHost, string TargetDir, bool DirectPreferred);

/// <summary>
/// Reusable Fluent 2 cross-host SFTP transfer configuration body shared between native
/// <see cref="WpfUi.ContentDialog"/> and <see cref="CrossHostTransferDialog"/>.
/// </summary>
public partial class CrossHostTransferContent : UserControl
{
    private readonly List<HostItem> _targets;

    public HostItem? SelectedTarget { get; private set; }
    public string TargetDir => string.IsNullOrWhiteSpace(TargetDirBox.Text) ? "." : TargetDirBox.Text.Trim();
    public bool DirectPreferred => ChkDirect.IsChecked == true;
    public int AvailableTargetCount => _targets.Count;

    public CrossHostTransferContent(HostItem sourceHost, string sourcePath, IReadOnlyList<HostItem> allHosts)
    {
        InitializeComponent();
        SourceBox.Text = $"{sourceHost.Name}:{sourcePath}";
        _targets = allHosts.Where(h => h.Id != sourceHost.Id).ToList();

        foreach (var h in _targets)
            TargetHostCombo.Items.Add($"{h.Name} ({h.Username}@{DisplayFormatters.PrimaryEndpointLabel(h)})");

        if (TargetHostCombo.Items.Count > 0)
        {
            TargetHostCombo.SelectedIndex = 0;
            SelectedTarget = _targets[0];
        }
        else
        {
            TargetHostCombo.IsEnabled = false;
            ShowValidation("当前没有其他可用的目标主机，请先添加至少一台目标主机。", WpfUi.InfoBarSeverity.Warning);
        }
    }

    public void FocusPrimaryInput()
    {
        if (TargetHostCombo.IsEnabled)
            TargetDirBox.Focus();
    }

    public bool TryValidate(out string? errorMessage)
    {
        if (TargetHostCombo.SelectedIndex < 0 || TargetHostCombo.SelectedIndex >= _targets.Count)
        {
            errorMessage = "请先选择目标主机。";
            ShowValidation(errorMessage, WpfUi.InfoBarSeverity.Error);
            if (TargetHostCombo.IsEnabled)
                TargetHostCombo.Focus();
            return false;
        }

        SelectedTarget = _targets[TargetHostCombo.SelectedIndex];
        errorMessage = null;
        ShowValidation(null, WpfUi.InfoBarSeverity.Error);
        return true;
    }

    public CrossHostTransferResult ToResult()
    {
        if (SelectedTarget is null && TargetHostCombo.SelectedIndex >= 0 && TargetHostCombo.SelectedIndex < _targets.Count)
            SelectedTarget = _targets[TargetHostCombo.SelectedIndex];

        return new CrossHostTransferResult(
            SelectedTarget ?? throw new InvalidOperationException("No target host selected."),
            TargetDir,
            DirectPreferred);
    }

    private void ShowValidation(string? message, WpfUi.InfoBarSeverity severity)
    {
        bool open = !string.IsNullOrWhiteSpace(message);
        ValidationInfoBar.Severity = severity;
        ValidationInfoBar.Message = message ?? string.Empty;
        ValidationInfoBar.IsOpen = open;
        ValidationInfoBar.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnTargetHostSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (TargetHostCombo.SelectedIndex >= 0 && TargetHostCombo.SelectedIndex < _targets.Count)
        {
            SelectedTarget = _targets[TargetHostCombo.SelectedIndex];
            if (ValidationInfoBar.IsOpen)
                ShowValidation(null, WpfUi.InfoBarSeverity.Error);
        }
    }
}
