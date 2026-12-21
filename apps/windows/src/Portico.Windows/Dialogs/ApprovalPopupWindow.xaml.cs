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

public partial class ApprovalPopupWindow : Wpf.Ui.Controls.FluentWindow
{
    public ApprovalPopupChoice Choice { get; private set; } = ApprovalPopupChoice.Dismissed;
    public event Action<ApprovalPopupChoice>? DecisionMade;
    private bool _decisionReported;

    public ApprovalPopupWindow(ApprovalRecord rec)
    {
        InitializeComponent();
        TxtRisk.Text = DisplayFormatters.FormatRiskLabel(rec.Risk);
        TxtMeta.Text = $"目标主机：{rec.HostName}   ·   来源：{rec.Source ?? "AI Agent"}";
        CommandBox.Text = rec.Command;
        TxtReason.Text = $"触发原因：{rec.Reason}";

        if (rec.HostCautions.Count > 0)
        {
            CautionsInfoBar.Message = string.Join(" · ", rec.HostCautions);
            CautionsInfoBar.IsOpen = true;
        }

        Loaded += (_, _) =>
        {
            ThemeManager.ApplyWindowChrome(this, ThemeManager.Current);
            PositionBottomRight();
        };
        Closed += (_, _) =>
        {
            if (!_decisionReported)
            {
                _decisionReported = true;
                DecisionMade?.Invoke(Choice);
            }
        };
    }

    private void PositionBottomRight()
    {
        var work = SystemParameters.WorkArea;
        const double margin = 18;
        Left = Math.Max(work.Left + margin, work.Right - ActualWidth - margin);
        Top = Math.Max(work.Top + margin, work.Bottom - ActualHeight - margin);
    }

    private void OnApproveClick(object sender, RoutedEventArgs e) { Choice = ApprovalPopupChoice.Approve; Close(); }
    private void OnHandoverClick(object sender, RoutedEventArgs e) { Choice = ApprovalPopupChoice.Handover; Close(); }
    private void OnRejectClick(object sender, RoutedEventArgs e) { Choice = ApprovalPopupChoice.Reject; Close(); }
}
