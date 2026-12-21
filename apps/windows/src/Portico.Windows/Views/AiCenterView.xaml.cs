using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using Portico.Windows.Models;
using Portico.Windows.Services;

namespace Portico.Windows.Views;

public partial class AiCenterView : UserControl
{
    private DaemonClient? _client;
    private bool _suppressPolicyEvent;
    private readonly HashSet<string> _notifiedPendingIds = new();

    public event Action<string>? ToastRequested;
    public event Action<int>? PendingCountChanged;
    public event Action<ApprovalRecord>? NewPendingApprovalArrived;

    public AiCenterView()
    {
        InitializeComponent();
    }

    public void Attach(DaemonClient client) => _client = client;

    public void LoadFixture(string mode, List<ApprovalRecord> approvals, AiActivitySnapshot activity)
    {
        SetPolicyRadio(mode);
        RenderApprovals(approvals, notifyNew: false);
        RenderActivity(activity);
    }

    public async Task RefreshAsync(bool notifyPopup = true)
    {
        if (_client is null) return;
        try
        {
            var approvals = await _client.CallAsync<List<ApprovalRecord>>("approval.list", new Dictionary<string, object?> { ["only_pending"] = false });
            RenderApprovals(approvals, notifyNew: notifyPopup);
            int pending = approvals.Count(a => a.State.Equals("pending", StringComparison.OrdinalIgnoreCase));
            PendingCountChanged?.Invoke(pending);
        }
        catch { }

        try
        {
            var snap = await _client.CallAsync<AiActivitySnapshot>("ai.activity");
            RenderActivity(snap);
        }
        catch { }

        try
        {
            JsonNode? pol = await _client.CallRawAsync("config.ai_approval.get");
            string mode = pol?["mode"]?.GetValue<string>() ?? "guard_high_risk";
            SetPolicyRadio(mode);
        }
        catch { }
    }

    private void SetPolicyRadio(string mode)
    {
        _suppressPolicyEvent = true;
        try
        {
            ModeGuardHighRisk.IsChecked = mode == "guard_high_risk";
            ModeStrict.IsChecked = mode == "strict";
            ModeDelegate.IsChecked = mode == "delegate_to_agent";
            TxtPolicyDesc.Text = mode switch
            {
                "strict" => "Strict: both L2 controlled mutations and L3 high-risk commands require explicit desktop approval.",
                "delegate_to_agent" => "Pure Bridge: delegates approval decisions to your calling AI Agent (audit trail stays active).",
                _ => "L3 Safety Fuse (Recommended): L1/L2 delegated to host Agent; L3 destructive/sudo commands require approval."
            };
        }
        finally
        {
            _suppressPolicyEvent = false;
        }
    }

    private void RenderApprovals(List<ApprovalRecord> records, bool notifyNew)
    {
        ApprovalsPanel.Children.Clear();
        var pending = records.Where(r => r.State.Equals("pending", StringComparison.OrdinalIgnoreCase)).ToList();
        TxtApprovalsTitle.Text = $"PENDING APPROVALS ({pending.Count})";

        if (notifyNew)
        {
            foreach (var p in pending)
            {
                if (_notifiedPendingIds.Add(p.Id))
                    NewPendingApprovalArrived?.Invoke(p);
            }
        }

        if (records.Count == 0)
        {
            ApprovalsPanel.Children.Add(new TextBlock
            {
                Text = "No pending or recent AI approval requests.",
                Foreground = (Brush)FindResource("TextMutedBrush"),
                FontSize = 12
            });
            return;
        }

        foreach (var rec in records.Take(20))
        {
            bool isPending = rec.State.Equals("pending", StringComparison.OrdinalIgnoreCase);
            bool isHighRisk = rec.Risk.Contains("high", StringComparison.OrdinalIgnoreCase);

            var card = new Border
            {
                CornerRadius = new CornerRadius(9),
                Padding = new Thickness(12, 10, 12, 10),
                Margin = new Thickness(0, 0, 0, 8),
                Background = (Brush)FindResource("SurfaceAltBgBrush"),
                BorderThickness = new Thickness(1),
                BorderBrush = (Brush)FindResource(isPending && isHighRisk ? "DangerBrush" : "BorderSubtleBrush")
            };

            var sp = new StackPanel();
            var top = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
            var statePill = new Border
            {
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(7, 1.5, 7, 1.5),
                Background = (Brush)FindResource(isPending ? "WarningSoftBrush" : "SurfaceHoverBrush"),
                Child = new TextBlock
                {
                    Text = $"{rec.Risk.ToUpperInvariant()} · {rec.State.ToUpperInvariant()}",
                    FontSize = 10, FontWeight = FontWeights.Bold,
                    Foreground = (Brush)FindResource(isPending ? "WarningBrush" : "TextMutedBrush")
                }
            };
            DockPanel.SetDock(statePill, Dock.Right);
            top.Children.Add(statePill);
            top.Children.Add(new TextBlock
            {
                Text = $"{rec.HostName} · {rec.Source ?? "AI Agent"}",
                FontWeight = FontWeights.SemiBold, FontSize = 13,
                Foreground = (Brush)FindResource("TextPrimaryBrush")
            });
            sp.Children.Add(top);

            sp.Children.Add(new Border
            {
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(9, 6, 9, 6),
                Margin = new Thickness(0, 0, 0, 6),
                Background = (Brush)FindResource("TerminalBgBrush"),
                Child = new TextBlock
                {
                    Text = rec.Command, FontFamily = (FontFamily)FindResource("MonoFont"),
                    FontSize = 11.5, Foreground = (Brush)FindResource("TerminalFgBrush"), TextWrapping = TextWrapping.Wrap
                }
            });

            sp.Children.Add(new TextBlock
            {
                Text = rec.Reason, FontSize = 11.5, Foreground = (Brush)FindResource("TextSecondaryBrush"),
                TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, isPending ? 8 : 0)
            });

            if (isPending)
            {
                var btns = new StackPanel { Orientation = Orientation.Horizontal };
                var btnApprove = new Button { Content = "Approve", Style = (Style)FindResource("PrimaryButton"), Padding = new Thickness(11, 4, 11, 4), Margin = new Thickness(0, 0, 6, 0) };
                btnApprove.Click += async (_, _) => await DecideAsync(rec.Id, true);
                var btnHandover = new Button { Content = "Terminal Handover", Style = (Style)FindResource("SecondaryButton"), Padding = new Thickness(10, 4, 10, 4), Margin = new Thickness(0, 0, 6, 0) };
                btnHandover.Click += async (_, _) => await HandoverAsync(rec.Id);
                var btnReject = new Button { Content = "Reject", Style = (Style)FindResource("DangerButton"), Padding = new Thickness(10, 4, 10, 4) };
                btnReject.Click += async (_, _) => await DecideAsync(rec.Id, false);
                btns.Children.Add(btnApprove);
                btns.Children.Add(btnHandover);
                btns.Children.Add(btnReject);
                sp.Children.Add(btns);
            }

            card.Child = sp;
            ApprovalsPanel.Children.Add(card);
        }
    }

    private void RenderActivity(AiActivitySnapshot snap)
    {
        SessionsWrap.Children.Clear();
        if (snap.ActiveSessions.Count == 0)
        {
            SessionsWrap.Children.Add(new TextBlock
            {
                Text = "No active MCP / AI CLI clients connected right now",
                FontSize = 11.5, Foreground = (Brush)FindResource("TextMutedBrush")
            });
        }
        else
        {
            foreach (var s in snap.ActiveSessions)
            {
                var pill = new Border
                {
                    CornerRadius = new CornerRadius(10), Padding = new Thickness(9, 3, 9, 3), Margin = new Thickness(0, 0, 8, 2),
                    Background = (Brush)FindResource("SuccessSoftBrush")
                };
                var sp = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                sp.Children.Add(new Ellipse { Width = 7, Height = 7, Fill = (Brush)FindResource("SuccessBrush"), Margin = new Thickness(0, 0, 6, 0) });
                sp.Children.Add(new TextBlock
                {
                    Text = $"{s.ClientName} ({s.Transport}) · {s.CallCount} calls",
                    FontSize = 11, FontWeight = FontWeights.SemiBold, Foreground = (Brush)FindResource("SuccessBrush")
                });
                pill.Child = sp;
                SessionsWrap.Children.Add(pill);
            }
        }

        ActivityPanel.Children.Clear();
        TxtActivityTitle.Text = $"RECENT AI ACTIVITY ({snap.TotalCalls} TOTAL)";
        if (snap.RecentEvents.Count == 0)
        {
            ActivityPanel.Children.Add(new TextBlock
            {
                Text = "No AI calls recorded in this session yet.",
                Foreground = (Brush)FindResource("TextMutedBrush"), FontSize = 12
            });
            return;
        }
        foreach (var ev in snap.RecentEvents.Take(30))
        {
            var row = new Border
            {
                CornerRadius = new CornerRadius(7), Padding = new Thickness(10, 6.5, 10, 6.5), Margin = new Thickness(0, 0, 0, 5),
                Background = (Brush)FindResource("SurfaceAltBgBrush")
            };
            var sp = new StackPanel();
            var top = new DockPanel();
            var dur = new TextBlock
            {
                Text = ev.DurationMs is not null ? $"{ev.DurationMs}ms" : ev.Status,
                FontSize = 10.5, FontFamily = (FontFamily)FindResource("MonoFont"),
                Foreground = (Brush)FindResource("TextMutedBrush")
            };
            DockPanel.SetDock(dur, Dock.Right);
            top.Children.Add(dur);
            top.Children.Add(new TextBlock
            {
                Text = $"{ev.Action}{(string.IsNullOrWhiteSpace(ev.Host) ? "" : $" · {ev.Host}")}",
                FontSize = 12, FontFamily = (FontFamily)FindResource("MonoFont"), FontWeight = FontWeights.SemiBold,
                Foreground = (Brush)FindResource("TextPrimaryBrush")
            });
            sp.Children.Add(top);
            if (!string.IsNullOrWhiteSpace(ev.ResultSummary))
            {
                sp.Children.Add(new TextBlock
                {
                    Text = ev.ResultSummary, FontSize = 11, Foreground = (Brush)FindResource("TextSecondaryBrush"),
                    TextTrimming = TextTrimming.CharacterEllipsis
                });
            }
            row.Child = sp;
            ActivityPanel.Children.Add(row);
        }
    }

    public async Task DecideAsync(string id, bool approve)
    {
        if (_client is null) return;
        try
        {
            await _client.CallRawAsync("approval.decide", new Dictionary<string, object?> { ["id"] = id, ["approve"] = approve });
            ToastRequested?.Invoke(approve ? "Approved AI request" : "Rejected AI request");
            await RefreshAsync(notifyPopup: false);
        }
        catch (Exception ex) { ToastRequested?.Invoke($"Approval update failed: {ex.Message}"); }
    }

    public async Task HandoverAsync(string id)
    {
        if (_client is null) return;
        try
        {
            await _client.CallRawAsync("approval.handover", new Dictionary<string, object?> { ["id"] = id, ["terminal"] = "windows_terminal" });
            ToastRequested?.Invoke("Handed over command to Windows Terminal");
            await RefreshAsync(notifyPopup: false);
        }
        catch (Exception ex) { ToastRequested?.Invoke($"Handover failed: {ex.Message}"); }
    }

    private async void OnPolicyModeChanged(object sender, RoutedEventArgs e)
    {
        if (_suppressPolicyEvent || _client is null) return;
        if (sender is not RadioButton rb || rb.Tag is not string mode) return;
        try
        {
            await _client.CallRawAsync("config.ai_approval.set", new Dictionary<string, object?> { ["mode"] = mode });
            SetPolicyRadio(mode);
            ToastRequested?.Invoke($"AI approval policy set to {mode}");
        }
        catch (Exception ex) { ToastRequested?.Invoke($"Policy update failed: {ex.Message}"); }
    }

    private async void OnClearActivityClick(object sender, RoutedEventArgs e)
    {
        if (_client is null) return;
        try { await _client.CallRawAsync("ai.activity_clear"); await RefreshAsync(notifyPopup: false); }
        catch { }
    }

    private async void OnRefreshClick(object sender, RoutedEventArgs e) => await RefreshAsync(notifyPopup: false);
}
