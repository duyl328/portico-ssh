using System.Windows;
using Portico.Windows.Models;
using Portico.Windows.Themes;

namespace Portico.Windows.Dialogs;

public enum ApprovalPopupChoice
{
    Dismissed,
    Approve,
    Handover,
    Reject
}

public partial class ApprovalPopupWindow : Window
{
    public ApprovalPopupChoice Choice { get; private set; } = ApprovalPopupChoice.Dismissed;

    public ApprovalPopupWindow(ApprovalRecord rec)
    {
        InitializeComponent();
        TxtRisk.Text = rec.Risk.ToUpperInvariant();
        TxtMeta.Text = $"Target Host: {rec.HostName}   ·   Source: {rec.Source ?? "AI Agent"}";
        CommandBox.Text = rec.Command;
        TxtReason.Text = $"Reason: {rec.Reason}";

        if (rec.HostCautions.Count > 0)
        {
            CautionsBorder.Visibility = Visibility.Visible;
            TxtCautions.Text = "Host Cautions: " + string.Join(" · ", rec.HostCautions);
        }

        Loaded += (_, _) => ThemeManager.ApplyWindowChrome(this, ThemeManager.Current);
    }

    private void OnApproveClick(object sender, RoutedEventArgs e) { Choice = ApprovalPopupChoice.Approve; Close(); }
    private void OnHandoverClick(object sender, RoutedEventArgs e) { Choice = ApprovalPopupChoice.Handover; Close(); }
    private void OnRejectClick(object sender, RoutedEventArgs e) { Choice = ApprovalPopupChoice.Reject; Close(); }
}
