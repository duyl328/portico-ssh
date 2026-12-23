using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Portico.Windows.Controls;
using Portico.Windows.Models;
using Portico.Windows.Themes;
using WpfUi = Wpf.Ui.Controls;

namespace Portico.Windows.Dialogs;

public enum ApprovalPopupChoice
{
    Dismissed,
    Approve,
    Handover,
    Reject
}

public partial class ApprovalPopupWindow : WpfUi.FluentWindow
{
    private const long DefaultJitTtlSecs = 900;

    private readonly DispatcherTimer _countdownTimer;
    private ApprovalRecord? _record;
    private DateTimeOffset _countdownDeadline;
    private double _countdownTotalSecs;
    private bool _countdownPaused;
    private bool _isBusy;
    private bool _decisionReported;
    private bool _reusablePopup;
    private bool _forceClose;

    public string? CurrentApprovalId => _record?.Id;
    public ApprovalPopupChoice Choice { get; private set; } = ApprovalPopupChoice.Dismissed;

    public event Action<ApprovalPopupChoice>? DecisionMade;
    public event Func<string, Task>? ApproveRequested;
    public event Func<string, Task>? RejectRequested;
    public event Func<string, Task>? HandoverRequested;
    public event Action? Dismissed;
    public event Func<string, long, Task>? ApproveWithJitRequested;
    public event Func<string, string, bool, Task>? ApproveSudoPasswordRequested;
    public event Func<string, string, string, Task>? LearnRuleRequested;

    public ApprovalPopupWindow()
    {
        InitializeComponent();

        _countdownTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _countdownTimer.Tick += OnCountdownTick;

        Loaded += (_, _) =>
        {
            ThemeManager.ApplyWindowChrome(this, ThemeManager.Current);
            PositionBottomRight();
        };

        SizeChanged += (_, _) =>
        {
            if (IsLoaded && IsVisible)
                PositionBottomRight();
        };

        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible)
            {
                StopCountdownTimer();
                ClearSensitiveInputs();
            }
            else if (IsLoaded)
            {
                ScheduleRepositionBottomRight();
            }
        };

        Closing += OnWindowClosing;
        Closed += OnWindowClosed;
    }

    public ApprovalPopupWindow(ApprovalRecord rec) : this()
    {
        BindRecord(rec, remainingCount: 1);
    }

    public void ShowApproval(ApprovalRecord record, int remainingCount = 1)
    {
        _reusablePopup = true;
        _decisionReported = false;
        Choice = ApprovalPopupChoice.Dismissed;
        BindRecord(record, remainingCount);

        if (!IsVisible)
            Show();

        ScheduleRepositionBottomRight();
    }

    public void ForceClose()
    {
        _forceClose = true;
        Close();
    }

    private void BindRecord(ApprovalRecord rec, int remainingCount)
    {
        StopCountdownTimer();
        ClearSensitiveInputs();
        ClearErrors();

        _record = rec;
        _countdownPaused = false;
        _isBusy = false;

        // TitleBar badges & risk styling
        TxtRisk.Text = DisplayFormatters.FormatRiskLabel(rec.Risk);
        ApplyRiskBadgeResources(rec.Risk);

        SudoPill.Visibility = rec.RequiresSudo ? Visibility.Visible : Visibility.Collapsed;

        if (remainingCount > 1)
        {
            TxtQueueCount.Text = $"待审 {remainingCount}";
            QueuePill.Visibility = Visibility.Visible;
        }
        else
        {
            QueuePill.Visibility = Visibility.Collapsed;
        }

        // Header host tier badge + host name + source
        HostTierBadgeHost.Child = HostTierBadgeFactory.Create(rec.EffectiveHostTier);
        TxtHostName.Text = rec.HostName;
        TxtSource.Text = $"来源：{FormatSourceLabel(rec.Source)}";

        // Matched rule pill
        if (!string.IsNullOrWhiteSpace(rec.MatchedRule))
        {
            TxtMatchedRule.Text = $"命中规则: {rec.MatchedRule.Trim()}";
            MatchedRulePill.Visibility = Visibility.Visible;
        }
        else
        {
            TxtMatchedRule.Text = "";
            MatchedRulePill.Visibility = Visibility.Collapsed;
        }

        // Command & reason
        CommandBox.Text = rec.Command;
        if (!string.IsNullOrWhiteSpace(rec.Reason))
        {
            TxtReason.Text = $"触发原因：{rec.Reason}";
            TxtReason.Visibility = Visibility.Visible;
        }
        else
        {
            TxtReason.Text = "";
            TxtReason.Visibility = Visibility.Collapsed;
        }

        // Host cautions
        var cautions = rec.HostCautions.Where(c => !string.IsNullOrWhiteSpace(c)).Select(c => c.Trim()).ToList();
        if (cautions.Count > 0)
        {
            CautionsInfoBar.Message = string.Join(" · ", cautions);
            CautionsInfoBar.IsOpen = true;
        }
        else
        {
            CautionsInfoBar.Message = "";
            CautionsInfoBar.IsOpen = false;
        }

        // Mode evaluation
        bool isHandoverOnly = rec.IsHandoverOnly;
        bool isDeny = rec.EffectiveEffect == PolicyEffectHelper.Deny;
        bool isSudoMode = rec.RequiresSudo && !isHandoverOnly && !isDeny;
        bool showLearn = !rec.RequiresSudo && !isHandoverOnly && !isDeny;
        bool showJit = rec.CanGrantJit && !isSudoMode && !isHandoverOnly && !isDeny;
        bool showCountdown = rec.IsCountdownAuto && !isHandoverOnly && !isSudoMode && !isDeny;

        // HandoverOnly notice & button promotion
        HandoverNoticeBanner.Visibility = isHandoverOnly ? Visibility.Visible : Visibility.Collapsed;
        BtnHandover.Appearance = isHandoverOnly ? WpfUi.ControlAppearance.Primary : WpfUi.ControlAppearance.Secondary;

        // Sudo password panel
        SudoPasswordPanel.Visibility = isSudoMode ? Visibility.Visible : Visibility.Collapsed;
        ChkSaveSudoPassword.IsChecked = false;
        TxtSudoError.Text = "";
        TxtSudoError.Visibility = Visibility.Collapsed;

        // Learn-from-Popup
        LearnRulePanel.Visibility = showLearn ? Visibility.Visible : Visibility.Collapsed;
        ChkLearnRule.IsChecked = false;
        LearnPatternBox.Text = showLearn ? SecurityCommandHelper.SuggestCommandPattern(rec.Command) : "";
        LearnPatternBox.Visibility = Visibility.Collapsed;

        // Footer buttons visibility
        BtnApproveSudo.Visibility = isSudoMode ? Visibility.Visible : Visibility.Collapsed;
        BtnApprove.Visibility = (!isSudoMode && !isHandoverOnly && !isDeny) ? Visibility.Visible : Visibility.Collapsed;
        BtnApproveJit.Visibility = showJit ? Visibility.Visible : Visibility.Collapsed;

        bool hasActionRightOfHandover =
            BtnApproveSudo.Visibility == Visibility.Visible ||
            BtnApprove.Visibility == Visibility.Visible ||
            BtnApproveJit.Visibility == Visibility.Visible;
        BtnHandover.Margin = hasActionRightOfHandover ? new Thickness(0, 0, 6, 0) : new Thickness(0);

        // STG L2 Countdown bar
        if (showCountdown)
        {
            StartCountdown(rec);
        }
        else
        {
            CountdownBanner.Visibility = Visibility.Collapsed;
        }

        SetBusy(false);
        ScheduleRepositionBottomRight();
    }

    private void ApplyRiskBadgeResources(string? risk)
    {
        string normalized = (risk ?? "").Trim().ToLowerInvariant();
        (string bgKey, string fgKey, string iconKey) = normalized switch
        {
            "read_only" => ("BadgeSuccessBgBrush", "BadgeSuccessFgBrush", "StatusOnlineBrush"),
            "controlled" => ("BadgeWarnBgBrush", "BadgeWarnFgBrush", "ActionAmberBrush"),
            _ => ("BadgeDangerBgBrush", "BadgeDangerFgBrush", "ActionAmberBrush")
        };

        RiskBadge.SetResourceReference(Border.BackgroundProperty, bgKey);
        TxtRisk.SetResourceReference(TextBlock.ForegroundProperty, fgKey);
        TitleBarIcon.SetResourceReference(Control.ForegroundProperty, iconKey);
    }

    private static string FormatSourceLabel(string? source)
    {
        if (string.IsNullOrWhiteSpace(source)) return "AI Agent";
        return source.Trim().ToLowerInvariant() switch
        {
            "mcp" => "MCP Agent",
            "cli-ai" => "Portico CLI",
            _ => source.Trim()
        };
    }

    private void StartCountdown(ApprovalRecord rec)
    {
        double totalSecs = Math.Max(1.0, rec.CountdownSecs ?? 0);
        _countdownTotalSecs = totalSecs;
        _countdownPaused = false;

        DateTimeOffset now = DateTimeOffset.UtcNow;
        if (!string.IsNullOrWhiteSpace(rec.CreatedAt) &&
            DateTimeOffset.TryParse(rec.CreatedAt, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var createdAt))
        {
            _countdownDeadline = createdAt.AddSeconds(totalSecs);
        }
        else
        {
            _countdownDeadline = now.AddSeconds(totalSecs);
        }

        CountdownBanner.SetResourceReference(Border.BackgroundProperty, "BadgeWarnBgBrush");
        CountdownIcon.SetResourceReference(Control.ForegroundProperty, "BadgeWarnFgBrush");
        TxtCountdown.SetResourceReference(TextBlock.ForegroundProperty, "BadgeWarnFgBrush");
        CountdownProgressBar.SetResourceReference(ProgressBar.ForegroundProperty, "RingWarnBrush");
        BtnCancelCountdown.Visibility = Visibility.Visible;
        CountdownBanner.Visibility = Visibility.Visible;

        UpdateCountdownVisual();
        if ((_countdownDeadline - DateTimeOffset.UtcNow).TotalSeconds > 0)
            _countdownTimer.Start();
    }

    private void OnCountdownTick(object? sender, EventArgs e)
    {
        if (_countdownPaused || _record is null)
        {
            StopCountdownTimer();
            return;
        }
        UpdateCountdownVisual();
    }

    private void UpdateCountdownVisual()
    {
        double remaining = Math.Max(0.0, (_countdownDeadline - DateTimeOffset.UtcNow).TotalSeconds);
        remaining = Math.Min(_countdownTotalSecs, remaining);

        TxtCountdown.Text = $"{remaining:0.0}s 后自动放行";
        CountdownProgressBar.Value = _countdownTotalSecs > 0
            ? Math.Clamp((remaining / _countdownTotalSecs) * 100.0, 0.0, 100.0)
            : 0.0;

        if (remaining <= 0.0)
        {
            StopCountdownTimer();
        }
    }

    private void StopCountdownTimer()
    {
        if (_countdownTimer.IsEnabled)
            _countdownTimer.Stop();
    }

    private void OnCancelCountdownClick(object sender, RoutedEventArgs e)
    {
        _countdownPaused = true;
        StopCountdownTimer();
        BtnCancelCountdown.Visibility = Visibility.Collapsed;
        TxtCountdown.Text = "已取消倒计时 · 等待人工审批";
        CountdownBanner.SetResourceReference(Border.BackgroundProperty, "LatencyPillBgBrush");
        CountdownIcon.SetResourceReference(Control.ForegroundProperty, "TextSecondaryBrush");
        TxtCountdown.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
        CountdownProgressBar.SetResourceReference(ProgressBar.ForegroundProperty, "TextTertiaryBrush");
        ScheduleRepositionBottomRight();
    }

    private void OnLearnRuleToggled(object sender, RoutedEventArgs e)
    {
        bool checkedState = ChkLearnRule.IsChecked == true;
        LearnPatternBox.Visibility = checkedState ? Visibility.Visible : Visibility.Collapsed;
        ClearErrors();
        ScheduleRepositionBottomRight();
    }

    private void OnLearnPatternChanged(object sender, TextChangedEventArgs e)
    {
        ClearErrors();
    }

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
            {
                await LearnRuleRequested.Invoke(rec.HostName, pattern, PolicyEffectHelper.Allow);
            }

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

        StopCountdownTimer();
        SetBusy(true);
        ClearErrors();

        try
        {
            await ApproveWithJitRequested.Invoke(approvalId, DefaultJitTtlSecs);
            CompleteAsyncAction(approvalId);
        }
        catch (Exception ex)
        {
            SetBusy(false);
            ShowInlineError($"15 分钟 JIT 授权失败：{ex.Message}");
        }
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
                StopCountdownTimer();
                SetBusy(true);
                try
                {
                    await ApproveRequested.Invoke(approvalId);
                    CompleteAsyncAction(approvalId);
                }
                catch (Exception ex)
                {
                    SetBusy(false);
                    TxtSudoError.Text = $"授权执行失败：{ex.Message}";
                    TxtSudoError.Visibility = Visibility.Visible;
                    ScheduleRepositionBottomRight();
                }
                return;
            }

            Choice = ApprovalPopupChoice.Approve;
            FinishLegacyAction();
            return;
        }

        StopCountdownTimer();
        SetBusy(true);
        ClearErrors();

        try
        {
            await ApproveSudoPasswordRequested.Invoke(approvalId, password, saveForSubsequentSudo);
            CompleteAsyncAction(approvalId);
        }
        catch (Exception ex)
        {
            SetBusy(false);
            TxtSudoError.Text = $"sudo 授权执行失败：{ex.Message}";
            TxtSudoError.Visibility = Visibility.Visible;
            ScheduleRepositionBottomRight();
            SudoPasswordBox.Focus();
        }
    }

    private async void OnHandoverClick(object sender, RoutedEventArgs e)
    {
        if (_isBusy || _record is null) return;
        string approvalId = _record.Id;

        if (HandoverRequested is null)
        {
            Choice = ApprovalPopupChoice.Handover;
            FinishLegacyAction();
            return;
        }

        StopCountdownTimer();
        SetBusy(true);
        ClearErrors();

        try
        {
            await HandoverRequested.Invoke(approvalId);
            CompleteAsyncAction(approvalId);
        }
        catch (Exception ex)
        {
            SetBusy(false);
            ShowInlineError($"移交终端失败：{ex.Message}");
        }
    }

    private async void OnRejectClick(object sender, RoutedEventArgs e)
    {
        if (_isBusy || _record is null) return;
        string approvalId = _record.Id;

        if (RejectRequested is null)
        {
            Choice = ApprovalPopupChoice.Reject;
            FinishLegacyAction();
            return;
        }

        StopCountdownTimer();
        SetBusy(true);
        ClearErrors();

        try
        {
            await RejectRequested.Invoke(approvalId);
            CompleteAsyncAction(approvalId);
        }
        catch (Exception ex)
        {
            SetBusy(false);
            ShowInlineError($"拒绝操作失败：{ex.Message}");
        }
    }

    private void CompleteAsyncAction(string completedApprovalId)
    {
        SetBusy(false);
        // Only dismiss if the caller did not immediately advance this popup to a subsequent approval.
        if (!string.Equals(_record?.Id, completedApprovalId, StringComparison.Ordinal))
            return;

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

    private void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        StopCountdownTimer();
        ClearSensitiveInputs();

        if (_reusablePopup && !_forceClose && Application.Current?.MainWindow is { IsLoaded: true })
        {
            e.Cancel = true;
            Hide();
            if (!_decisionReported)
            {
                _decisionReported = true;
                Dismissed?.Invoke();
            }
        }
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        StopCountdownTimer();
        ClearSensitiveInputs();

        if (!_decisionReported)
        {
            _decisionReported = true;
            if (Choice == ApprovalPopupChoice.Dismissed)
                Dismissed?.Invoke();
            DecisionMade?.Invoke(Choice);
        }
    }

    private void SetBusy(bool busy)
    {
        _isBusy = busy;
        BtnApprove.IsEnabled = !busy;
        BtnApproveJit.IsEnabled = !busy;
        BtnApproveSudo.IsEnabled = !busy;
        BtnHandover.IsEnabled = !busy;
        BtnReject.IsEnabled = !busy;
        BtnCancelCountdown.IsEnabled = !busy;
        SudoPasswordBox.IsEnabled = !busy;
        ChkSaveSudoPassword.IsEnabled = !busy;
        ChkLearnRule.IsEnabled = !busy;
        LearnPatternBox.IsEnabled = !busy;
    }

    private void ShowInlineError(string message)
    {
        TxtInlineError.Text = message;
        ErrorBanner.Visibility = Visibility.Visible;
        ScheduleRepositionBottomRight();
    }

    private void ClearErrors()
    {
        TxtInlineError.Text = "";
        ErrorBanner.Visibility = Visibility.Collapsed;
    }

    private void ClearSensitiveInputs()
    {
        SudoPasswordBox.Clear();
    }

    private void ScheduleRepositionBottomRight()
    {
        if (!IsLoaded) return;
        Dispatcher.BeginInvoke(PositionBottomRight, DispatcherPriority.Loaded);
    }

    private void PositionBottomRight()
    {
        var work = SystemParameters.WorkArea;
        const double margin = 16;
        double width = ActualWidth > 0 ? ActualWidth : Width;
        double height = ActualHeight > 0 ? ActualHeight : DesiredSize.Height;
        if (double.IsNaN(width) || width <= 0) width = 460;
        if (double.IsNaN(height) || height <= 0) height = 280;

        Left = Math.Max(work.Left + margin, work.Right - width - margin);
        Top = Math.Max(work.Top + margin, work.Bottom - height - margin);
    }
}
