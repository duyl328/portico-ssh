using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Portico.Windows.Models;

namespace Portico.Windows.Dialogs;

public partial class ApprovalPopupWindow
{
    private void OnToggleCountdownClick(object sender, RoutedEventArgs e)
    {
        if (_isBusy || _record is null || _activeCountdown is null) return;

        var nowUtc = DateTimeOffset.UtcNow;
        if (_activeCountdown.IsPaused)
        {
            _queue.ResumeCountdown(_record.Id, nowUtc);
            ApplyCountdownVisualState();
            if (_queue.GetRemainingSeconds(_activeCountdown, DateTimeOffset.UtcNow) > 0.0)
                _countdownTimer.Start();
        }
        else
        {
            _queue.PauseCountdown(_record.Id, nowUtc);
            StopCountdownTimer();
            ApplyCountdownVisualState();
        }

        ScheduleRepositionBottomRight();
    }

    private void OnQueuePrevClick(object sender, RoutedEventArgs e) => SelectPreviousApproval();
    private void OnQueueNextClick(object sender, RoutedEventArgs e) => SelectNextApproval();

    private void OnWindowKeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers == ModifierKeys.Alt)
        {
            Key key = e.Key == Key.System ? e.SystemKey : e.Key;
            if (key == Key.Left && SelectPreviousApproval())
                e.Handled = true;
            else if (key == Key.Right && SelectNextApproval())
                e.Handled = true;
        }
    }

    private void OnLearnRuleToggled(object sender, RoutedEventArgs e)
    {
        bool checkedState = ChkLearnRule.IsChecked == true;
        LearnPatternBox.Visibility = checkedState ? Visibility.Visible : Visibility.Collapsed;
        ClearErrors();
        ScheduleRepositionBottomRight();
    }

    private void OnLearnPatternChanged(object sender, TextChangedEventArgs e) => ClearErrors();

    private void OnSudoPasswordChanged(object sender, RoutedEventArgs e)
    {
        TxtSudoError.Text = "";
        TxtSudoError.Visibility = Visibility.Collapsed;
        ClearErrors();
    }

    private void OnSudoPasswordKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            OnApproveSudoClick(sender, e);
        }
    }

    private async void OnApproveClick(object sender, RoutedEventArgs e)
    {
        if (_isBusy || _record is null) return;
        var rec = _record;
        string approvalId = rec.Id;

        bool wantsLearn = LearnRulePanel.Visibility == Visibility.Visible && ChkLearnRule.IsChecked == true;
        string pattern = LearnPatternBox.Text.Trim();
        if (wantsLearn && string.IsNullOrWhiteSpace(pattern))
        {
            ShowInlineError("请输入要记住的命令前缀规则，或取消勾选自动放行。");
            LearnPatternBox.Focus();
            return;
        }

        if (ApproveRequested is null && (!wantsLearn || LearnRuleRequested is null))
        {
            Choice = ApprovalPopupChoice.Approve;
            FinishLegacyAction();
            return;
        }

        StopCountdownTimer();
        SetBusy(true);
        ClearErrors();

        try
        {
            if (wantsLearn && LearnRuleRequested is not null)
                await LearnRuleRequested.Invoke(rec.HostName, pattern, PolicyEffectHelper.Allow);

            if (ApproveRequested is not null)
            {
                await ApproveRequested.Invoke(approvalId);
                CompleteAsyncAction(approvalId);
            }
            else
            {
                Choice = ApprovalPopupChoice.Approve;
                FinishLegacyAction();
            }
        }
        catch (Exception ex)
        {
            SetBusy(false);
            ShowInlineError($"批准操作失败：{ex.Message}");
        }
    }

    private async void OnApproveJitClick(object sender, RoutedEventArgs e)
    {
        if (_isBusy || _record is null) return;
        string approvalId = _record.Id;

        if (ApproveWithJitRequested is null)
        {
            if (ApproveRequested is not null)
            {
                OnApproveClick(sender, e);
                return;
            }
            Choice = ApprovalPopupChoice.Approve;
            FinishLegacyAction();
            return;
        }

        await ExecuteAsyncDecision(
            approvalId,
            () => ApproveWithJitRequested.Invoke(approvalId, DefaultJitTtlSecs),
            "15 分钟 JIT 授权失败");
    }

    private async void OnApproveSudoClick(object sender, RoutedEventArgs e)
    {
        if (_isBusy || _record is null) return;
        string approvalId = _record.Id;

        string password = SudoPasswordBox.Password;
        if (string.IsNullOrEmpty(password))
        {
            TxtSudoError.Text = "请输入主机 sudo 密码后再授权执行。";
            TxtSudoError.Visibility = Visibility.Visible;
            ScheduleRepositionBottomRight();
            SudoPasswordBox.Focus();
            return;
        }

        bool saveForSubsequentSudo = ChkSaveSudoPassword.IsChecked == true;
        SudoPasswordBox.Clear();
        TxtSudoError.Text = "";
        TxtSudoError.Visibility = Visibility.Collapsed;

        if (ApproveSudoPasswordRequested is null)
        {
            if (ApproveRequested is not null)
            {
                await ExecuteAsyncDecision(approvalId, () => ApproveRequested.Invoke(approvalId), "授权执行失败", isSudoError: true);
                return;
            }

            Choice = ApprovalPopupChoice.Approve;
            FinishLegacyAction();
            return;
        }

        await ExecuteAsyncDecision(
            approvalId,
            () => ApproveSudoPasswordRequested.Invoke(approvalId, password, saveForSubsequentSudo),
            "sudo 授权执行失败",
            isSudoError: true);
    }

    private async void OnHandoverClick(object sender, RoutedEventArgs e)
    {
        if (_isBusy || _record is null) return;
        if (HandoverRequested is null)
        {
            Choice = ApprovalPopupChoice.Handover;
            FinishLegacyAction();
            return;
        }
        await ExecuteAsyncDecision(_record.Id, () => HandoverRequested.Invoke(_record.Id), "移交终端失败");
    }

    private async void OnRejectClick(object sender, RoutedEventArgs e)
    {
        if (_isBusy || _record is null) return;
        if (RejectRequested is null)
        {
            Choice = ApprovalPopupChoice.Reject;
            FinishLegacyAction();
            return;
        }
        await ExecuteAsyncDecision(_record.Id, () => RejectRequested.Invoke(_record.Id), "拒绝操作失败");
    }

    private async Task ExecuteAsyncDecision(string approvalId, Func<Task> action, string errorPrefix, bool isSudoError = false)
    {
        StopCountdownTimer();
        SetBusy(true);
        ClearErrors();

        try
        {
            await action();
            CompleteAsyncAction(approvalId);
        }
        catch (Exception ex)
        {
            SetBusy(false);
            if (isSudoError)
            {
                TxtSudoError.Text = $"{errorPrefix}：{ex.Message}";
                TxtSudoError.Visibility = Visibility.Visible;
                ScheduleRepositionBottomRight();
                SudoPasswordBox.Focus();
            }
            else
            {
                ShowInlineError($"{errorPrefix}：{ex.Message}");
            }
        }
    }

    private void CompleteAsyncAction(string completedApprovalId)
    {
        SetBusy(false);

        // If the caller already switched the popup to another approval during the async callback, keep it.
        if (!string.Equals(_record?.Id, completedApprovalId, StringComparison.Ordinal))
            return;

        var nextInQueue = _queue.Remove(completedApprovalId);
        if (nextInQueue is not null)
        {
            BindActiveRecord(nextInQueue);
            return;
        }

        _decisionReported = true;
        StopCountdownTimer();
        ClearSensitiveInputs();

        if (_reusablePopup)
            Hide();
        else
            Close();
    }

    private void FinishLegacyAction()
    {
        StopCountdownTimer();
        ClearSensitiveInputs();

        if (_reusablePopup)
        {
            _decisionReported = true;
            DecisionMade?.Invoke(Choice);
            Hide();
        }
        else
        {
            Close();
        }
    }
}
