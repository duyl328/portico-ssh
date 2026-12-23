using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using Portico.Windows.Models;
using Wpf.Ui.Controls;

namespace Portico.Windows.Views;

public partial class AiCenterView
{
    private AiActivitySnapshot _lastActivitySnapshot = new();
    private string? _selectedSessionFilterKey;
    private bool _groupActivityBySession = true;

    private sealed record SessionSummaryItem(
        string Key,
        string AgentKind,
        string DisplayName,
        string? SessionLabel,
        bool IsOnline,
        int CallCount,
        string LatestTimestamp);

    private sealed record CollapsedEventItem(
        AiActivityEvent Primary,
        int RepeatCount,
        long? TotalDurationMs);

    private void RenderActivity(AiActivitySnapshot snap)
    {
        _lastActivitySnapshot = snap ?? new AiActivitySnapshot();
        var summaries = CollectSessionSummaries(_lastActivitySnapshot);

        if (_selectedSessionFilterKey is not null &&
            !summaries.Any(s => s.Key == _selectedSessionFilterKey))
        {
            _selectedSessionFilterKey = null;
        }

        SessionsWrap.Children.Clear();
        SessionsWrap.Children.Add(BuildSessionFilterPill(
            label: $"全部 ({_lastActivitySnapshot.RecentEvents.Count})",
            agentKind: "all",
            isOnline: false,
            isSelected: _selectedSessionFilterKey is null,
            onClick: () =>
            {
                _selectedSessionFilterKey = null;
                RenderActivity(_lastActivitySnapshot);
            }));

        if (summaries.Count == 0)
        {
            var emptySession = new System.Windows.Controls.TextBlock
            {
                Text = "当前暂无在线 MCP / AI CLI 会话",
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(6, 0, 0, 0)
            };
            emptySession.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextTertiaryBrush");
            SessionsWrap.Children.Add(emptySession);
        }
        else
        {
            foreach (var s in summaries)
            {
                var label = string.IsNullOrWhiteSpace(s.SessionLabel)
                    ? $"{s.DisplayName} · {s.CallCount}"
                    : $"{s.DisplayName} · {s.SessionLabel} ({s.CallCount})";
                var key = s.Key;
                SessionsWrap.Children.Add(BuildSessionFilterPill(
                    label: label,
                    agentKind: s.AgentKind,
                    isOnline: s.IsOnline,
                    isSelected: _selectedSessionFilterKey == key,
                    onClick: () =>
                    {
                        _selectedSessionFilterKey = _selectedSessionFilterKey == key ? null : key;
                        RenderActivity(_lastActivitySnapshot);
                    }));
            }
        }

        var modePill = BuildSessionFilterPill(
            label: _groupActivityBySession ? "视图：按会话分组" : "视图：时间线",
            agentKind: "mode",
            isOnline: false,
            isSelected: false,
            onClick: () =>
            {
                _groupActivityBySession = !_groupActivityBySession;
                RenderActivity(_lastActivitySnapshot);
            });
        modePill.Margin = new Thickness(4, 0, 0, 2);
        SessionsWrap.Children.Add(modePill);

        ActivityPanel.Children.Clear();
        var filteredEvents = _lastActivitySnapshot.RecentEvents
            .Where(ev => _selectedSessionFilterKey is null || ev.SessionGroupKey == _selectedSessionFilterKey)
            .Take(50)
            .ToList();

        TxtActivityTitle.Text = _selectedSessionFilterKey is null
            ? $"实时调用记录（累计 {_lastActivitySnapshot.TotalCalls} 次）"
            : $"实时调用记录（已筛选 {filteredEvents.Count} / {_lastActivitySnapshot.RecentEvents.Count} 条）";

        if (filteredEvents.Count == 0)
        {
            ActivityPanel.Children.Add(BuildEmptyCard(
                _selectedSessionFilterKey is null ? "尚无 AI 调用记录。" : "当前 Agent / 会话筛选下暂无记录。"));
            return;
        }

        if (_groupActivityBySession)
        {
            var groups = new List<(string Key, List<AiActivityEvent> Events)>();
            var groupMap = new Dictionary<string, List<AiActivityEvent>>();
            foreach (var ev in filteredEvents)
            {
                if (!groupMap.TryGetValue(ev.SessionGroupKey, out var list))
                {
                    list = new List<AiActivityEvent>();
                    groupMap[ev.SessionGroupKey] = list;
                    groups.Add((ev.SessionGroupKey, list));
                }
                list.Add(ev);
            }

            foreach (var (key, events) in groups)
            {
                var summary = summaries.FirstOrDefault(s => s.Key == key);
                var collapsed = CollapseConsecutivePolls(events);
                ActivityPanel.Children.Add(BuildSessionGroupHeader(events[0], summary?.IsOnline ?? false, collapsed.Count));
                foreach (var item in collapsed)
                {
                    ActivityPanel.Children.Add(BuildActivityEventCard(item, showAgentBadge: false));
                }
            }
        }
        else
        {
            foreach (var item in CollapseConsecutivePolls(filteredEvents))
            {
                ActivityPanel.Children.Add(BuildActivityEventCard(item, showAgentBadge: true));
            }
        }
    }

    private static List<SessionSummaryItem> CollectSessionSummaries(AiActivitySnapshot snap)
    {
        var map = new Dictionary<string, SessionSummaryItem>();
        var order = new List<string>();
        foreach (var s in snap.ActiveSessions)
        {
            var key = $"sess:{s.SessionId}";
            map[key] = new SessionSummaryItem(
                key,
                s.ResolvedAgentKind,
                s.AgentDisplayName,
                s.ResolvedSessionTag,
                true,
                (int)s.CallCount,
                "9999");
            order.Add(key);
        }

        var counts = new Dictionary<string, int>();
        foreach (var ev in snap.RecentEvents)
        {
            var key = ev.SessionGroupKey;
            counts[key] = counts.TryGetValue(key, out var prev) ? prev + 1 : 1;
            if (!map.ContainsKey(key))
            {
                map[key] = new SessionSummaryItem(
                    key,
                    ev.ResolvedAgentKind,
                    ev.AgentDisplayName,
                    ev.ResolvedSessionTag,
                    false,
                    0,
                    ev.Timestamp);
                order.Add(key);
            }
        }

        return order
            .Select(k =>
            {
                var baseItem = map[k];
                var count = Math.Max(baseItem.CallCount, counts.TryGetValue(k, out var c) ? c : 0);
                return baseItem with { CallCount = count };
            })
            .OrderByDescending(s => s.IsOnline)
            .ThenByDescending(s => s.LatestTimestamp, StringComparer.Ordinal)
            .ToList();
    }

    private static bool IsCollapsiblePoll(AiActivityEvent ev)
    {
        var act = (ev.Action ?? "").ToLowerInvariant();
        return act is "exec_poll" or "exec.poll" or "ai.exec_poll"
            or "read_output" or "exec.read_output" or "ai.read_output";
    }

    private static List<CollapsedEventItem> CollapseConsecutivePolls(List<AiActivityEvent> events)
    {
        var result = new List<CollapsedEventItem>(events.Count);
        foreach (var ev in events)
        {
            if (result.Count > 0)
            {
                var last = result[^1];
                if (IsCollapsiblePoll(ev) &&
                    IsCollapsiblePoll(last.Primary) &&
                    ev.SessionGroupKey == last.Primary.SessionGroupKey &&
                    ev.Action == last.Primary.Action &&
                    ev.Command == last.Primary.Command &&
                    ev.Host == last.Primary.Host &&
                    ev.Status == last.Primary.Status)
                {
                    long? totalDur = (last.TotalDurationMs ?? 0) + (ev.DurationMs ?? 0);
                    result[^1] = last with { RepeatCount = last.RepeatCount + 1, TotalDurationMs = totalDur };
                    continue;
                }
            }
            result.Add(new CollapsedEventItem(ev, 1, ev.DurationMs));
        }
        return result;
    }

    private static Color ResolveAgentAccentColor(string agentKind) => AiAgentIdentityHelper.NormalizeKind(agentKind) switch
    {
        "antigravity" => Color.FromRgb(87, 99, 240),
        "codex" => Color.FromRgb(16, 163, 127),
        "claude-code" => Color.FromRgb(217, 119, 43),
        "cursor" => Color.FromRgb(15, 140, 210),
        "gemini-cli" => Color.FromRgb(133, 84, 230),
        "windsurf" => Color.FromRgb(12, 168, 164),
        "zed" => Color.FromRgb(64, 120, 199),
        _ => Color.FromRgb(118, 126, 142)
    };

    private Border BuildSessionFilterPill(
        string label,
        string agentKind,
        bool isOnline,
        bool isSelected,
        Action onClick)
    {
        var accent = ResolveAgentAccentColor(agentKind);
        var border = new Border
        {
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(9, 4, 9, 4),
            Margin = new Thickness(0, 0, 6, 4),
            Cursor = Cursors.Hand,
            BorderThickness = new Thickness(isSelected ? 1.25 : 1)
        };

        if (isSelected)
        {
            border.Background = new SolidColorBrush(Color.FromArgb(34, accent.R, accent.G, accent.B));
            border.BorderBrush = new SolidColorBrush(Color.FromArgb(180, accent.R, accent.G, accent.B));
        }
        else
        {
            border.SetResourceReference(Border.BackgroundProperty, "CardSubtleBgBrush");
            border.SetResourceReference(Border.BorderBrushProperty, "CardOutlineBrush");
        }

        var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        if (isOnline)
        {
            var dot = new Ellipse { Width = 6, Height = 6, Margin = new Thickness(0, 0, 5, 0), VerticalAlignment = VerticalAlignment.Center };
            dot.SetResourceReference(Shape.FillProperty, "StatusOnlineBrush");
            row.Children.Add(dot);
        }
        else if (agentKind is not "all" and not "mode")
        {
            var dot = new Ellipse
            {
                Width = 6,
                Height = 6,
                Margin = new Thickness(0, 0, 5, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Fill = new SolidColorBrush(accent)
            };
            row.Children.Add(dot);
        }

        var tb = new System.Windows.Controls.TextBlock
        {
            Text = label,
            FontSize = 11.5,
            FontWeight = isSelected ? FontWeights.SemiBold : FontWeights.Medium,
            VerticalAlignment = VerticalAlignment.Center
        };
        if (isSelected)
            tb.Foreground = new SolidColorBrush(accent);
        else
            tb.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextPrimaryBrush");
        row.Children.Add(tb);

        border.Child = row;
        border.MouseLeftButtonUp += (_, _) => onClick();
        return border;
    }

    private Border BuildAgentBadge(AiActivityEvent ev)
    {
        var accent = ResolveAgentAccentColor(ev.ResolvedAgentKind);
        var label = string.IsNullOrWhiteSpace(ev.ResolvedSessionTag)
            ? ev.AgentDisplayName
            : $"{ev.AgentDisplayName} · {ev.ResolvedSessionTag}";
        var badge = new Border
        {
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(7, 1.5, 7, 1.5),
            Margin = new Thickness(0, 0, 6, 0),
            Background = new SolidColorBrush(Color.FromArgb(28, accent.R, accent.G, accent.B)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(80, accent.R, accent.G, accent.B)),
            BorderThickness = new Thickness(0.75),
            VerticalAlignment = VerticalAlignment.Center
        };
        badge.Child = new System.Windows.Controls.TextBlock
        {
            Text = label,
            FontSize = 10.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(accent)
        };
        return badge;
    }

    private Border BuildSessionGroupHeader(AiActivityEvent sample, bool isOnline, int itemCount)
    {
        var bar = new Border
        {
            CornerRadius = new CornerRadius(7),
            Padding = new Thickness(10, 6, 10, 6),
            Margin = new Thickness(0, 6, 0, 6)
        };
        bar.SetResourceReference(Border.BackgroundProperty, "CardSubtleBgBrush");

        var dock = new DockPanel();
        var countText = new System.Windows.Controls.TextBlock
        {
            Text = isOnline ? $"在线 · {itemCount} 条" : $"{itemCount} 条",
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center
        };
        countText.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, isOnline ? "StatusOnlineBrush" : "TextTertiaryBrush");
        DockPanel.SetDock(countText, Dock.Right);
        dock.Children.Add(countText);

        var left = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        left.Children.Add(BuildAgentBadge(sample));
        if (!string.IsNullOrWhiteSpace(sample.Host))
        {
            var hostTxt = new System.Windows.Controls.TextBlock
            {
                Text = sample.Host,
                FontSize = 11.5,
                VerticalAlignment = VerticalAlignment.Center
            };
            hostTxt.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextSecondaryBrush");
            left.Children.Add(hostTxt);
        }
        dock.Children.Add(left);
        bar.Child = dock;
        return bar;
    }

    private Wpf.Ui.Controls.Card BuildActivityEventCard(CollapsedEventItem item, bool showAgentBadge)
    {
        var ev = item.Primary;
        var card = CreateItemCard(new Thickness(14, 10, 14, 10), new Thickness(0, 0, 0, 8));
        var sp = new StackPanel();
        var top = new DockPanel();
        var right = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

        if (!string.IsNullOrWhiteSpace(ev.Command) && ev.Action.Contains("exec", StringComparison.OrdinalIgnoreCase))
        {
            var btnBookmark = new Wpf.Ui.Controls.Button
            {
                Content = "收藏",
                ToolTip = "收藏为原子指令以便后续复用",
                Appearance = ControlAppearance.Secondary,
                Padding = new Thickness(7, 2, 7, 2),
                FontSize = 10.5,
                Margin = new Thickness(0, 0, 5, 0)
            };
            btnBookmark.Click += async (_, _) => await BookmarkEventCommandAsync(ev);
            right.Children.Add(btnBookmark);

            var btnGuard = new Wpf.Ui.Controls.Button
            {
                Content = "标 L3",
                ToolTip = "将首指令标为 L3 高危安全策略",
                Appearance = ControlAppearance.Secondary,
                Padding = new Thickness(6, 2, 6, 2),
                FontSize = 10.5,
                Margin = new Thickness(0, 0, 6, 0)
            };
            btnGuard.Click += async (_, _) => await MarkEventHighRiskAsync(ev);
            right.Children.Add(btnGuard);
        }

        if (item.RepeatCount > 1)
        {
            var repPill = new Border
            {
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(6, 1, 6, 1),
                Margin = new Thickness(0, 0, 6, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            repPill.SetResourceReference(Border.BackgroundProperty, "CardSubtleBgBrush");
            var repTxt = new System.Windows.Controls.TextBlock
            {
                Text = $"×{item.RepeatCount}",
                FontSize = 10.5,
                FontWeight = FontWeights.SemiBold
            };
            repTxt.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextSecondaryBrush");
            repPill.Child = repTxt;
            right.Children.Add(repPill);
        }

        var statusPill = BuildTonePill(
            DisplayFormatters.FormatAiStatusLabel(ev.Status),
            DisplayFormatters.ResolveAiStatusTone(ev.Status));
        if (item.TotalDurationMs is not null)
            statusPill.Margin = new Thickness(0, 0, 6, 0);
        right.Children.Add(statusPill);

        if (item.TotalDurationMs is not null)
        {
            var dur = new System.Windows.Controls.TextBlock
            {
                Text = $"{item.TotalDurationMs}ms",
                FontSize = 11,
                VerticalAlignment = VerticalAlignment.Center
            };
            Typography.SetNumeralAlignment(dur, FontNumeralAlignment.Tabular);
            dur.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextTertiaryBrush");
            right.Children.Add(dur);
        }

        DockPanel.SetDock(right, Dock.Right);
        top.Children.Add(right);

        var leftTitle = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        if (showAgentBadge)
            leftTitle.Children.Add(BuildAgentBadge(ev));

        var actionTitle = new System.Windows.Controls.TextBlock
        {
            Text = $"{ev.Action}{(string.IsNullOrWhiteSpace(ev.Host) ? "" : $" · {ev.Host}")}",
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        actionTitle.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextPrimaryBrush");
        leftTitle.Children.Add(actionTitle);
        top.Children.Add(leftTitle);
        sp.Children.Add(top);

        if (!string.IsNullOrWhiteSpace(ev.Task))
        {
            var taskBlock = new System.Windows.Controls.TextBlock
            {
                Text = $"意图：{ev.Task}",
                FontSize = 11.5,
                FontWeight = FontWeights.Medium,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(0, 4, 0, 0)
            };
            taskBlock.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextPrimaryBrush");
            sp.Children.Add(taskBlock);
        }

        if (!string.IsNullOrWhiteSpace(ev.Command))
        {
            var cmdBlock = new System.Windows.Controls.TextBlock
            {
                Text = ev.Command,
                FontSize = 11.5,
                FontFamily = (FontFamily)FindResource("MonoFont"),
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(0, 4, 0, 0),
                ToolTip = ev.Command
            };
            cmdBlock.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextBodyBrush");
            sp.Children.Add(cmdBlock);
        }

        if (!string.IsNullOrWhiteSpace(ev.ResultSummary))
        {
            var summaryBlock = new System.Windows.Controls.TextBlock
            {
                Text = ev.ResultSummary,
                FontSize = 11.5,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(0, 2, 0, 0)
            };
            summaryBlock.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextSecondaryBrush");
            sp.Children.Add(summaryBlock);
        }

        if (!string.IsNullOrWhiteSpace(ev.ResultPreview))
        {
            var previewBox = new Border
            {
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(9, 7, 9, 7),
                Margin = new Thickness(0, 6, 0, 0),
                Visibility = Visibility.Collapsed
            };
            previewBox.SetResourceReference(Border.BackgroundProperty, "TerminalBgBrush");
            var previewText = new System.Windows.Controls.TextBlock
            {
                Text = ev.ResultPreview,
                FontFamily = (FontFamily)FindResource("MonoFont"),
                FontSize = 11,
                TextWrapping = TextWrapping.Wrap
            };
            previewText.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TerminalFgBrush");
            previewBox.Child = previewText;

            var togglePreview = new System.Windows.Controls.TextBlock
            {
                Text = "查看返回预览 ▸",
                FontSize = 11,
                FontWeight = FontWeights.Medium,
                Margin = new Thickness(0, 5, 0, 0),
                Cursor = Cursors.Hand
            };
            togglePreview.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "NavAccentBarBrush");
            togglePreview.MouseLeftButtonUp += (_, _) =>
            {
                bool expand = previewBox.Visibility != Visibility.Visible;
                previewBox.Visibility = expand ? Visibility.Visible : Visibility.Collapsed;
                togglePreview.Text = expand ? "收起返回预览 ▾" : "查看返回预览 ▸";
            };
            sp.Children.Add(togglePreview);
            sp.Children.Add(previewBox);
        }

        card.Content = sp;
        return card;
    }
}
