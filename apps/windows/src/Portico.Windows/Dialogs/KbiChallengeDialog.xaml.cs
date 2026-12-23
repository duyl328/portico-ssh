using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Portico.Windows.Models;
using Portico.Windows.Themes;
using WpfUi = Wpf.Ui.Controls;

namespace Portico.Windows.Dialogs;

public partial class KbiChallengeDialog : WpfUi.FluentWindow
{
    private readonly DispatcherTimer _expiryTimer;
    private readonly List<Control> _promptControls = new();
    private readonly List<string> _promptLabels = new();

    private KbiChallengeModel? _challenge;
    private bool _isSubmitting;
    private bool _isExpired;
    private bool _completed;

    public string? CurrentChallengeId => _challenge?.ChallengeId;

    public event Func<string, List<string>, Task>? SubmitRequested;
    public event Func<string, Task>? CancelRequested;

    public KbiChallengeDialog()
    {
        InitializeComponent();

        _expiryTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _expiryTimer.Tick += (_, _) => UpdateExpiryState();

        Loaded += (_, _) =>
        {
            ThemeManager.ApplyWindowChrome(this, ThemeManager.Current);
            FocusFirstPromptDeferred();
        };

        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible)
            {
                StopExpiryTimer();
                ClearAllPasswordBoxes();
            }
        };

        Closing += OnWindowClosing;
        Closed += (_, _) =>
        {
            StopExpiryTimer();
            ClearAllPasswordBoxes();
        };
    }

    public KbiChallengeDialog(KbiChallengeModel challenge) : this()
    {
        SetChallenge(challenge);
    }

    public void SetChallenge(KbiChallengeModel challenge)
    {
        StopExpiryTimer();
        ClearAllPasswordBoxes();
        ClearError();

        _challenge = challenge;
        _isSubmitting = false;
        _isExpired = false;
        _completed = false;

        TxtHostName.Text = string.IsNullOrWhiteSpace(challenge.HostName) ? "SSH 主机" : challenge.HostName.Trim();

        if (!string.IsNullOrWhiteSpace(challenge.Username))
        {
            TxtUsername.Text = $"用户: {challenge.Username.Trim()}";
            UsernameBadge.Visibility = Visibility.Visible;
        }
        else
        {
            TxtUsername.Text = "";
            UsernameBadge.Visibility = Visibility.Collapsed;
        }

        // Optional challenge name & instructions
        string name = (challenge.Name ?? "").Trim();
        string instructions = (challenge.Instructions ?? "").Trim();
        bool hasName = !string.IsNullOrEmpty(name);
        bool hasInstructions = !string.IsNullOrEmpty(instructions);

        TxtChallengeName.Text = name;
        TxtChallengeName.Visibility = hasName ? Visibility.Visible : Visibility.Collapsed;
        TxtChallengeName.Margin = hasInstructions ? new Thickness(0, 0, 0, 4) : new Thickness(0);

        TxtChallengeInstructions.Text = instructions;
        TxtChallengeInstructions.Visibility = hasInstructions ? Visibility.Visible : Visibility.Collapsed;
        InstructionsCard.Visibility = (hasName || hasInstructions) ? Visibility.Visible : Visibility.Collapsed;

        // Build dynamic prompts
        PromptsPanel.Children.Clear();
        _promptControls.Clear();
        _promptLabels.Clear();

        if (challenge.Prompts.Count == 0)
        {
            var note = new TextBlock
            {
                Text = "远端服务器请求确认此次键盘交互式身份验证，无需输入附加字段。",
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 2, 0, 4)
            };
            note.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
            PromptsPanel.Children.Add(note);
        }
        else
        {
            for (int i = 0; i < challenge.Prompts.Count; i++)
            {
                int promptIndex = i;
                var prompt = challenge.Prompts[i];
                string labelText = CleanPromptLabel(prompt.Prompt, i);
                _promptLabels.Add(labelText);

                var group = new StackPanel
                {
                    Margin = new Thickness(0, i == 0 ? 0 : 10, 0, 0)
                };

                var lbl = new TextBlock
                {
                    Text = labelText,
                    FontSize = 12,
                    FontWeight = FontWeights.Medium,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 0, 0, 5)
                };
                lbl.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
                group.Children.Add(lbl);

                Control inputControl;
                if (prompt.Echo)
                {
                    var textBox = new WpfUi.TextBox
                    {
                        PlaceholderText = "输入验证码或回答"
                    };
                    textBox.TextChanged += (_, _) => ClearError();
                    textBox.KeyDown += (s, args) => OnPromptKeyDown(promptIndex, args);
                    inputControl = textBox;
                }
                else
                {
                    var passwordBox = new WpfUi.PasswordBox
                    {
                        PlaceholderText = "输入 2FA / OTP 验证码或口令",
                        RevealButtonEnabled = true
                    };
                    passwordBox.PasswordChanged += (_, _) => ClearError();
                    passwordBox.KeyDown += (s, args) => OnPromptKeyDown(promptIndex, args);
                    inputControl = passwordBox;
                }

                _promptControls.Add(inputControl);
                group.Children.Add(inputControl);
                PromptsPanel.Children.Add(group);
            }
        }

        BtnSubmit.Content = challenge.Prompts.Count == 0 ? "确认继续" : "提交验证";
        SetInputsEnabled(true);
        UpdateExpiryState();

        if (!_isExpired && challenge.ExpiresAt != default)
            _expiryTimer.Start();

        if (IsLoaded)
            FocusFirstPromptDeferred();
    }

    private void UpdateExpiryState()
    {
        if (_challenge is null)
        {
            StopExpiryTimer();
            return;
        }

        if (_challenge.ExpiresAt == default)
        {
            _isExpired = false;
            TxtExpiry.Text = "等待验证";
            ExpiryBadge.SetResourceReference(Border.BackgroundProperty, "LatencyPillBgBrush");
            TxtExpiry.SetResourceReference(TextBlock.ForegroundProperty, "LatencyPillFgBrush");
            return;
        }

        TimeSpan remaining = _challenge.Remaining;
        if (remaining <= TimeSpan.Zero)
        {
            _isExpired = true;
            StopExpiryTimer();
            TxtExpiry.Text = "验证已超时";
            ExpiryBadge.SetResourceReference(Border.BackgroundProperty, "BadgeDangerBgBrush");
            TxtExpiry.SetResourceReference(TextBlock.ForegroundProperty, "BadgeDangerFgBrush");
            BtnSubmit.IsEnabled = false;
            SetPromptInputsEnabled(false);
            ShowError("验证已超时，请取消后重新发起连接。");
            return;
        }

        _isExpired = false;
        int totalSecs = Math.Max(1, (int)Math.Ceiling(remaining.TotalSeconds));
        int mins = totalSecs / 60;
        int secs = totalSecs % 60;
        TxtExpiry.Text = $"剩余 {mins:D2}:{secs:D2}";

        if (totalSecs <= 15)
        {
            ExpiryBadge.SetResourceReference(Border.BackgroundProperty, "BadgeWarnBgBrush");
            TxtExpiry.SetResourceReference(TextBlock.ForegroundProperty, "BadgeWarnFgBrush");
        }
        else
        {
            ExpiryBadge.SetResourceReference(Border.BackgroundProperty, "LatencyPillBgBrush");
            TxtExpiry.SetResourceReference(TextBlock.ForegroundProperty, "LatencyPillFgBrush");
        }
    }

    private void OnPromptKeyDown(int index, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;

        if (index + 1 < _promptControls.Count)
        {
            _promptControls[index + 1].Focus();
        }
        else
        {
            _ = SubmitAsync();
        }
    }

    private async void OnSubmitClick(object sender, RoutedEventArgs e)
    {
        await SubmitAsync();
    }

    private async Task SubmitAsync()
    {
        if (_isSubmitting || _isExpired || _challenge is null) return;

        // Re-check expiry right before submission
        UpdateExpiryState();
        if (_isExpired) return;

        var responses = new List<string>(_promptControls.Count);
        for (int i = 0; i < _promptControls.Count; i++)
        {
            string value = _promptControls[i] switch
            {
                WpfUi.PasswordBox pb => pb.Password.Trim('\r', '\n'),
                WpfUi.TextBox tb => tb.Text.Trim('\r', '\n'),
                _ => ""
            };

            if (string.IsNullOrWhiteSpace(value))
            {
                string label = i < _promptLabels.Count ? _promptLabels[i] : $"验证项 {i + 1}";
                ShowError($"请填写「{label}」后再提交。");
                _promptControls[i].Focus();
                return;
            }
            responses.Add(value);
        }

        string challengeId = _challenge.ChallengeId;
        ClearAllPasswordBoxes();
        ClearError();
        _isSubmitting = true;
        SetInputsEnabled(false);

        try
        {
            if (SubmitRequested is not null)
                await SubmitRequested.Invoke(challengeId, responses);

            _completed = true;
            StopExpiryTimer();
            Close();
        }
        catch (Exception ex)
        {
            _isSubmitting = false;
            if (!_isExpired)
                SetInputsEnabled(true);
            else
                BtnCancel.IsEnabled = true;

            ShowError($"提交验证失败：{ex.Message}");
            FocusFirstPromptDeferred();
        }
    }

    private async void OnCancelClick(object sender, RoutedEventArgs e)
    {
        if (_isSubmitting) return;
        _isSubmitting = true;
        _completed = true;
        StopExpiryTimer();
        ClearAllPasswordBoxes();
        SetInputsEnabled(false);

        string? challengeId = _challenge?.ChallengeId;
        try
        {
            if (!string.IsNullOrWhiteSpace(challengeId) && CancelRequested is not null)
                await CancelRequested.Invoke(challengeId);
        }
        catch
        {
            // Allow dialog to close cleanly even if cancellation RPC fails or challenge already expired.
        }
        finally
        {
            Close();
        }
    }

    private void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        StopExpiryTimer();
        ClearAllPasswordBoxes();

        if (!_completed && !string.IsNullOrWhiteSpace(_challenge?.ChallengeId) && CancelRequested is not null)
        {
            _completed = true;
            string challengeId = _challenge.ChallengeId;
            _ = NotifyCancelOnCloseAsync(challengeId);
        }
    }

    private async Task NotifyCancelOnCloseAsync(string challengeId)
    {
        try
        {
            if (CancelRequested is not null)
                await CancelRequested.Invoke(challengeId);
        }
        catch
        {
            // Swallow errors during window close cleanup.
        }
    }

    private void SetInputsEnabled(bool enabled)
    {
        BtnSubmit.IsEnabled = enabled && !_isExpired;
        BtnCancel.IsEnabled = enabled;
        SetPromptInputsEnabled(enabled && !_isExpired);
    }

    private void SetPromptInputsEnabled(bool enabled)
    {
        foreach (var ctrl in _promptControls)
            ctrl.IsEnabled = enabled;
    }

    private void ClearAllPasswordBoxes()
    {
        foreach (var ctrl in _promptControls)
        {
            if (ctrl is WpfUi.PasswordBox pb)
                pb.Clear();
        }
    }

    private void FocusFirstPromptDeferred()
    {
        if (_promptControls.Count == 0 || _isExpired || _isSubmitting) return;
        Dispatcher.BeginInvoke(() =>
        {
            if (_promptControls.Count > 0 && _promptControls[0].IsEnabled)
                _promptControls[0].Focus();
        }, DispatcherPriority.Input);
    }

    private void StopExpiryTimer()
    {
        if (_expiryTimer.IsEnabled)
            _expiryTimer.Stop();
    }

    private void ShowError(string message)
    {
        TxtError.Text = message;
        ErrorBanner.Visibility = Visibility.Visible;
    }

    private void ClearError()
    {
        TxtError.Text = "";
        ErrorBanner.Visibility = Visibility.Collapsed;
    }

    private static string CleanPromptLabel(string? raw, int index)
    {
        string cleaned = (raw ?? "").Trim().TrimEnd(':', '：').Trim();
        return string.IsNullOrEmpty(cleaned) ? $"验证项 {index + 1}" : cleaned;
    }
}
