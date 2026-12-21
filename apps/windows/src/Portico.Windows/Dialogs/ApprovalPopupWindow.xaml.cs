using System.Windows;
using System.Windows.Input;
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

    public ApprovalPopupWindow(ApprovalRecord rec)
    {
        InitializeComponent();
        TxtRisk.Text = rec.Risk.ToLowerInvariant() switch
        {
            "critical" => "极高风险",
            "high" => "高风险",
            "medium" => "中风险",
            _ => rec.Risk.ToUpperInvariant()
        };
        TxtMeta.Text = $"目标主机：{rec.HostName}   ·   来源：{rec.Source ?? "AI Agent"}";
        CommandBox.Text = rec.Command;
        TxtReason.Text = $"触发原因：{rec.Reason}";

        if (rec.HostCautions.Count > 0)
        {
            CautionsBorder.Visibility = Visibility.Visible;
            TxtCautions.Text = "主机安全禁忌：" + string.Join(" · ", rec.HostCautions);
        }

        Loaded += (_, _) => ThemeManager.ApplyWindowChrome(this, ThemeManager.Current);
    }

    private void OnHeaderDragMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed)
            DragMove();
    }

    private void OnApproveClick(object sender, RoutedEventArgs e) { Choice = ApprovalPopupChoice.Approve; Close(); }
    private void OnHandoverClick(object sender, RoutedEventArgs e) { Choice = ApprovalPopupChoice.Handover; Close(); }
    private void OnRejectClick(object sender, RoutedEventArgs e) { Choice = ApprovalPopupChoice.Reject; Close(); }
}
