using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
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
    private readonly ApprovalPopupQueueController _queue = new();
    private ApprovalRecord? _record;
    private ApprovalCountdownState? _activeCountdown;
    private bool _isBusy;
    private bool _decisionReported;
    private bool _reusablePopup;
    private bool _forceClose;

    public string? CurrentApprovalId => _record?.Id;
    public ApprovalPopupChoice Choice { get; private set; } = ApprovalPopupChoice.Dismissed;
    public int QueueCount => _queue.DisplayCount;
    public int CurrentQueueIndex => _queue.CurrentIndex;
    public IReadOnlyList<ApprovalRecord> QueuedApprovals => _queue.Items;
    public bool IsCountdownPaused => _record is not null && _queue.IsCountdownPaused(_record.Id);

    public event Action<ApprovalPopupChoice>? DecisionMade;
    public event Action<ApprovalRecord>? ActiveApprovalChanged;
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
        _queue.SetSingle(rec, externalRemainingCount: 1);
        BindActiveRecord(rec);
    }

    public ApprovalPopupWindow(IEnumerable<ApprovalRecord> records) : this()
    {
        SetQueue(records);
    }

    public void ShowApproval(ApprovalRecord record, int remainingCount = 1)
    {
        _reusablePopup = true;
        _decisionReported = false;
        Choice = ApprovalPopupChoice.Dismissed;

        _queue.SetSingle(record, externalRemainingCount: remainingCount);
        BindActiveRecord(record);

        if (!IsVisible)
            Show();

        ScheduleRepositionBottomRight();
    }

    public void ShowApprovals(IEnumerable<ApprovalRecord> records, string? selectApprovalId = null)
    {
        _reusablePopup = true;
        _decisionReported = false;
        Choice = ApprovalPopupChoice.Dismissed;

        SetQueue(records, selectApprovalId);
        if (_record is null)
            return;

        if (!IsVisible)
            Show();

        ScheduleRepositionBottomRight();
    }

    public void SetQueue(IEnumerable<ApprovalRecord> records, string? selectApprovalId = null)
    {
        var active = _queue.SetQueue(records, selectApprovalId);
        if (active is null)
        {
            StopCountdownTimer();
            ClearSensitiveInputs();
            _record = null;
            _activeCountdown = null;
            UpdateQueueChrome();
            return;
        }

        BindActiveRecord(active);
    }

    public void EnqueueApproval(ApprovalRecord record, bool focusNew = false)
    {
        var active = _queue.Enqueue(record, focusNew);
        if (focusNew || _record is null || string.Equals(_record.Id, active.Id, StringComparison.Ordinal))
            BindActiveRecord(active);
        else
            UpdateQueueChrome();
    }

    public bool SelectPreviousApproval()
    {
        if (_isBusy) return false;
        var prev = _queue.MovePrevious();
        if (prev is null) return false;
        BindActiveRecord(prev);
        return true;
    }

    public bool SelectNextApproval()
    {
        if (_isBusy) return false;
        var next = _queue.MoveNext();
        if (next is null) return false;
        BindActiveRecord(next);
        return true;
    }

    public void ForceClose()
    {
        _forceClose = true;
        Close();
    }

    private void BindActiveRecord(ApprovalRecord rec)
    {
        StopCountdownTimer();
        ClearSensitiveInputs();
        ClearErrors();

        _record = rec;
        _activeCountdown = null;
        _isBusy = false;

        bool isHandoverOnly = rec.IsHandoverOnly;
        bool isDeny = rec.EffectiveEffect == PolicyEffectHelper.Deny;
        bool isSudoMode = rec.RequiresSudo && !isHandoverOnly && !isDeny;
        bool showLearn = !rec.RequiresSudo && !isHandoverOnly && !isDeny;
        bool showJit = rec.CanGrantJit && !isSudoMode && !isHandoverOnly && !isDeny;
        bool showCountdown = rec.IsCountdownAuto && !isHandoverOnly && !isSudoMode && !isDeny;

        TxtRisk.Text = DisplayFormatters.FormatRiskLabel(rec.Risk);
        ApplyRiskSemantics(rec.Risk, isHandoverOnly, isDeny, rec.RequiresSudo);
        SudoPill.Visibility = rec.RequiresSudo ? Visibility.Visible : Visibility.Collapsed;
        UpdateQueueChrome();

        HostTierBadgeHost.Child = HostTierBadgeFactory.Create(rec.EffectiveHostTier);
        TxtHostName.Text = rec.HostName;
        TxtHostName.ToolTip = rec.HostName;
        TxtSource.Text = $"来源：{FormatSourceLabel(rec.Source)}";

        if (!string.IsNullOrWhiteSpace(rec.MatchedRule))
        {
            string ruleText = $"命中规则: {rec.MatchedRule.Trim()}";
            TxtMatchedRule.Text = ruleText;
            TxtMatchedRule.ToolTip = ruleText;
            MatchedRulePill.Visibility = Visibility.Visible;
        }
        else
        {
            TxtMatchedRule.Text = "";
            MatchedRulePill.Visibility = Visibility.Collapsed;
        }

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

        var cautions = rec.HostCautions
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Select(c => c.Trim())
            .ToList();
        if (cautions.Count > 0)
        {
            CautionsInfoBar.Message = string.Join(" · ", cautions);
            CautionsInfoBar.Visibility = Visibility.Visible;
            CautionsInfoBar.IsOpen = true;
        }
        else
        {
            CautionsInfoBar.Message = "";
            CautionsInfoBar.IsOpen = false;
            CautionsInfoBar.Visibility = Visibility.Collapsed;
        }

        HandoverNoticeBanner.Visibility = isHandoverOnly ? Visibility.Visible : Visibility.Collapsed;
        BtnHandover.Appearance = isHandoverOnly ? WpfUi.ControlAppearance.Primary : WpfUi.ControlAppearance.Secondary;

        SudoPasswordPanel.Visibility = isSudoMode ? Visibility.Visible : Visibility.Collapsed;
        ChkSaveSudoPassword.IsChecked = false;
        TxtSudoError.Text = "";
        TxtSudoError.Visibility = Visibility.Collapsed;

        LearnRulePanel.Visibility = showLearn ? Visibility.Visible : Visibility.Collapsed;
        ChkLearnRule.IsChecked = false;
        LearnPatternBox.Text = showLearn ? SecurityCommandHelper.SuggestCommandPattern(rec.Command) : "";
        LearnPatternBox.Visibility = Visibility.Collapsed;

        BtnApproveSudo.Visibility = isSudoMode ? Visibility.Visible : Visibility.Collapsed;
        BtnApprove.Visibility = (!isSudoMode && !isHandoverOnly && !isDeny) ? Visibility.Visible : Visibility.Collapsed;
        BtnApproveJit.Visibility = showJit ? Visibility.Visible : Visibility.Collapsed;

        bool hasActionRightOfHandover =
            BtnApproveSudo.Visibility == Visibility.Visible ||
            BtnApprove.Visibility == Visibility.Visible ||
            BtnApproveJit.Visibility == Visibility.Visible;
        BtnHandover.Margin = hasActionRightOfHandover ? new Thickness(0, 0, 8, 0) : new Thickness(0);

        if (showCountdown)
        {
            _activeCountdown = _queue.EnsureCountdownState(rec, DateTimeOffset.UtcNow);
            CountdownBanner.Visibility = Visibility.Visible;
            ApplyCountdownVisualState();
            if (!_activeCountdown.IsPaused && _queue.GetRemainingSeconds(_activeCountdown, DateTimeOffset.UtcNow) > 0)
                _countdownTimer.Start();
        }
        else
        {
            CountdownBanner.Visibility = Visibility.Collapsed;
        }

        SetBusy(false);
        ActiveApprovalChanged?.Invoke(rec);
        ScheduleRepositionBottomRight();
    }

    private void UpdateQueueChrome()
    {
        string text = _queue.FormatQueueBadgeText();
        if (string.IsNullOrEmpty(text))
        {
            QueuePill.Visibility = Visibility.Collapsed;
            BtnQueuePrev.Visibility = Visibility.Collapsed;
            BtnQueueNext.Visibility = Visibility.Collapsed;
            return;
        }

        TxtQueueCount.Text = text;
        QueuePill.Visibility = Visibility.Visible;
        Visibility navVis = _queue.CanNavigate ? Visibility.Visible : Visibility.Collapsed;
        BtnQueuePrev.Visibility = navVis;
        BtnQueueNext.Visibility = navVis;
        BtnQueuePrev.IsEnabled = !_isBusy && _queue.CanMovePrevious;
        BtnQueueNext.IsEnabled = !_isBusy && _queue.CanMoveNext;
    }

    private void ApplyRiskSemantics(string? risk, bool isHandoverOnly, bool isDeny, bool requiresSudo)
    {
        string normalized = (risk ?? "").Trim().ToLowerInvariant();
        if (normalized == "read_only" && !isDeny && !requiresSudo)
        {
            RiskQuietDot.Visibility = Visibility.Visible;
            RiskBadge.SetResourceReference(Border.BackgroundProperty, "QuietLatencyBgBrush");
            RiskBadge.SetResourceReference(Border.BorderBrushProperty, "QuietTierBorderBrush");
            TxtRisk.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
        }
        else if (normalized == "controlled" && !isDeny && !requiresSudo)
        {
            RiskQuietDot.Visibility = Visibility.Collapsed;
            RiskBadge.SetResourceReference(Border.BackgroundProperty, "StatusWarnBgBrush");
            RiskBadge.BorderBrush = System.Windows.Media.Brushes.Transparent;
            TxtRisk.SetResourceReference(TextBlock.ForegroundProperty, "StatusWarnBrush");
        }
        else
        {
            RiskQuietDot.Visibility = Visibility.Collapsed;
            RiskBadge.SetResourceReference(Border.BackgroundProperty, "StatusDangerBgBrush");
            RiskBadge.BorderBrush = System.Windows.Media.Brushes.Transparent;
            TxtRisk.SetResourceReference(TextBlock.ForegroundProperty, "StatusDangerBrush");
        }

        string accentKey = (normalized is not ("read_only" or "controlled") || requiresSudo || isDeny)
            ? "StatusDangerBrush"
            : isHandoverOnly
                ? "HandoverBrush"
                : normalized == "controlled"
                    ? "StatusWarnBrush"
                    : "AccentFillColorDefaultBrush";

        TitleBarIcon.SetResourceReference(Control.ForegroundProperty, accentKey);
        CommandRiskBar.SetResourceReference(Border.BackgroundProperty, accentKey);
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

    private void OnCountdownTick(object? sender, EventArgs e)
    {
        if (_activeCountdown is null || _activeCountdown.IsPaused || _record is null)
        {
            StopCountdownTimer();
            return;
        }
        ApplyCountdownVisualState();
    }

    private void ApplyCountdownVisualState()
    {
        if (_activeCountdown is null) return;
        var nowUtc = DateTimeOffset.UtcNow;
        double remaining = _queue.GetRemainingSeconds(_activeCountdown, nowUtc);
        double percent = _queue.GetProgressPercent(_activeCountdown, nowUtc);

        CountdownProgressBar.Value = percent;

        if (_activeCountdown.IsPaused)
        {
            CountdownBanner.SetResourceReference(Border.BackgroundProperty, "QuietLatencyBgBrush");
            CountdownInfoBar.Severity = WpfUi.InfoBarSeverity.Informational;
            CountdownInfoBar.Title = "已暂停自动放行";
            CountdownInfoBar.Message = $"剩余 {remaining:0.0}s · 等待人工审批";
            CountdownProgressBar.SetResourceReference(ProgressBar.ForegroundProperty, "TextFillColorTertiaryBrush");
            BtnCancelCountdown.Content = "恢复倒计时";
            BtnCancelCountdown.IsEnabled = !_isBusy && remaining > 0.0;
            StopCountdownTimer();
            return;
        }

        CountdownBanner.SetResourceReference(Border.BackgroundProperty, "SystemFillColorCautionBackgroundBrush");
        CountdownInfoBar.Severity = WpfUi.InfoBarSeverity.Warning;
        CountdownInfoBar.Title = "STG L2 自动放行";
        CountdownInfoBar.Message = remaining > 0.0 ? $"{remaining:0.0}s 后自动放行" : "0.0s · 等待守护进程自动放行";
        CountdownProgressBar.SetResourceReference(ProgressBar.ForegroundProperty, "StatusWarnBrush");
        BtnCancelCountdown.Content = "取消倒计时";
        BtnCancelCountdown.IsEnabled = !_isBusy && remaining > 0.0;

        if (remaining <= 0.0)
            StopCountdownTimer();
    }

    private void StopCountdownTimer()
    {
        if (_countdownTimer.IsEnabled)
            _countdownTimer.Stop();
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
        BtnCancelCountdown.IsEnabled = !busy && (_activeCountdown is null || _queue.GetRemainingSeconds(_activeCountdown, DateTimeOffset.UtcNow) > 0.0);
        BtnQueuePrev.IsEnabled = !busy && _queue.CanMovePrevious;
        BtnQueueNext.IsEnabled = !busy && _queue.CanMoveNext;
        SudoPasswordBox.IsEnabled = !busy;
        ChkSaveSudoPassword.IsEnabled = !busy;
        ChkLearnRule.IsEnabled = !busy;
        LearnPatternBox.IsEnabled = !busy;
    }

    private void ShowInlineError(string message)
    {
        ErrorBanner.Message = message;
        ErrorBanner.Visibility = Visibility.Visible;
        ErrorBanner.IsOpen = true;
        ScheduleRepositionBottomRight();
    }

    private void ClearErrors()
    {
        ErrorBanner.Message = "";
        ErrorBanner.IsOpen = false;
        ErrorBanner.Visibility = Visibility.Collapsed;
    }

    private void ClearSensitiveInputs() => SudoPasswordBox.Clear();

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
