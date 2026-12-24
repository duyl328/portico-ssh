using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using Portico.Windows.Models;
using Wpf.Ui.Controls;

namespace Portico.Windows.Views;

public partial class AiCenterView
{
    private AiActivitySnapshot _lastActivitySnapshot = new();
    private string? _selectedSessionFilterKey;
    private string? _selectedHostFilter;
    private bool _groupActivityBySession = true;
    private bool _suppressHostFilterEvent;
    private readonly HashSet<string> _collapsedGroupKeys = new(StringComparer.Ordinal);

    private sealed record SessionSummaryItem(
        string Key,
        string AgentKind,
        string DisplayName,
        string? SessionLabel,
        bool IsOnline,
        string? LastHost,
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

        if (_selectedSessionFilterKey is not null && !summaries.Any(s => s.Key == _selectedSessionFilterKey))
            _selectedSessionFilterKey = null;

        var distinctHosts = _lastActivitySnapshot.RecentEvents
            .Where(e => !string.IsNullOrWhiteSpace(e.Host))
            .Select(e => e.Host!.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(h => h, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (_selectedHostFilter is not null && !distinctHosts.Contains(_selectedHostFilter, StringComparer.OrdinalIgnoreCase))
            _selectedHostFilter = null;

        SyncHostFilterCombo(distinctHosts);
        RenderSessionFilterStrip(summaries);

        ActivityPanel.Children.Clear();
        var filteredEvents = _lastActivitySnapshot.RecentEvents
            .Where(ev => _selectedSessionFilterKey is null || ev.SessionGroupKey == _selectedSessionFilterKey)
            .Where(ev => _selectedHostFilter is null || string.Equals(ev.Host?.Trim(), _selectedHostFilter, StringComparison.OrdinalIgnoreCase))
            .Take(60)
            .ToList();

        bool hasFilter = _selectedSessionFilterKey is not null || _selectedHostFilter is not null;
        TxtActivityTitle.Text = !hasFilter
            ? $"实时调用记录（累计 {_lastActivitySnapshot.TotalCalls} 次）"
            : $"实时调用记录（已筛选 {filteredEvents.Count} / {_lastActivitySnapshot.RecentEvents.Count} 条）";

        if (filteredEvents.Count == 0)
        {
            ActivityPanel.Children.Add(AiCenterUiPrimitives.BuildEmptyCard(
                !hasFilter ? "尚无 AI 调用记录。" : "当前 Agent / 主机筛选条件下暂无记录。"));
            return;
        }

        if (_groupActivityBySession)
        {
            var groups = new List<(string Key, List<AiActivityEvent> Events)>();
            var groupMap = new Dictionary<string, List<AiActivityEvent>>(StringComparer.Ordinal);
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
                bool isCollapsed = _collapsedGroupKeys.Contains(key);
                ActivityPanel.Children.Add(BuildSessionGroupHeader(key, events[0], summary?.IsOnline ?? false, collapsed.Count, isCollapsed));
                if (!isCollapsed)
                {
                    foreach (var item in collapsed)
                        ActivityPanel.Children.Add(BuildActivityEventCard(item, showAgentBadge: false));
                }
            }
        }
        else
        {
            foreach (var item in CollapseConsecutivePolls(filteredEvents))
                ActivityPanel.Children.Add(BuildActivityEventCard(item, showAgentBadge: true));
        }
    }

    private void SyncHostFilterCombo(List<string> hosts)
    {
        if (HostFilterCombo is null) return;
        _suppressHostFilterEvent = true;
        try
        {
            if (hosts.Count <= 1)
            {
                HostFilterCombo.Visibility = Visibility.Collapsed;
                HostFilterCombo.Items.Clear();
                return;
            }

            HostFilterCombo.Visibility = Visibility.Visible;
            HostFilterCombo.Items.Clear();
            HostFilterCombo.Items.Add(new ComboBoxItem { Content = "全部主机", Tag = "" });
            int selectedIdx = 0;
            for (int i = 0; i < hosts.Count; i++)
            {
                HostFilterCombo.Items.Add(new ComboBoxItem { Content = hosts[i], Tag = hosts[i] });
                if (_selectedHostFilter is not null && string.Equals(hosts[i], _selectedHostFilter, StringComparison.OrdinalIgnoreCase))
                    selectedIdx = i + 1;
            }
            HostFilterCombo.SelectedIndex = selectedIdx;
        }
        finally
        {
            _suppressHostFilterEvent = false;
        }
    }

    private void RenderSessionFilterStrip(List<SessionSummaryItem> summaries)
    {
        SessionsWrap.Children.Clear();
        SessionsWrap.Children.Add(AiCenterUiPrimitives.BuildSessionFilterPill(
            label: $"全部 ({_lastActivitySnapshot.RecentEvents.Count})",
            agentKind: "all",
            isOnline: false,
            isSelected: _selectedSessionFilterKey is null,
            automationId: "AiSessionChip_all",
            onClick: () => { _selectedSessionFilterKey = null; RenderActivity(_lastActivitySnapshot); }));

        if (summaries.Count == 0)
        {
            var emptySession = new System.Windows.Controls.TextBlock
            {
                Text = "当前暂无在线 MCP / AI CLI 会话",
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(6, 0, 0, 0)
            };
            emptySession.SetResourceReference(FrameworkElement.StyleProperty, "FluentCaptionMutedStyle");
            SessionsWrap.Children.Add(emptySession);
            return;
        }

        foreach (var s in summaries)
        {
            string label = string.IsNullOrWhiteSpace(s.SessionLabel)
                ? $"{s.DisplayName} · {s.CallCount}"
                : $"{s.DisplayName} · {s.SessionLabel} ({s.CallCount})";
            string key = s.Key;
            SessionsWrap.Children.Add(AiCenterUiPrimitives.BuildSessionFilterPill(
                label: label,
                agentKind: s.AgentKind,
                isOnline: s.IsOnline,
                isSelected: _selectedSessionFilterKey == key,
                automationId: $"AiSessionChip_{key}",
                onClick: () =>
                {
                    _selectedSessionFilterKey = _selectedSessionFilterKey == key ? null : key;
                    RenderActivity(_lastActivitySnapshot);
                }));
        }
    }

    private static List<SessionSummaryItem> CollectSessionSummaries(AiActivitySnapshot snap)
    {
        var map = new Dictionary<string, SessionSummaryItem>(StringComparer.Ordinal);
        var order = new List<string>();
        foreach (var s in snap.ActiveSessions)
        {
            string key = $"sess:{s.SessionId}";
            map[key] = new SessionSummaryItem(
                key, s.ResolvedAgentKind, s.AgentDisplayName, s.ResolvedSessionTag,
                IsOnline: true, LastHost: s.LastHost, CallCount: (int)s.CallCount, LatestTimestamp: "9999");
            order.Add(key);
        }

        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var ev in snap.RecentEvents)
        {
            string key = ev.SessionGroupKey;
            counts[key] = counts.TryGetValue(key, out var prev) ? prev + 1 : 1;
            if (!map.ContainsKey(key))
            {
                map[key] = new SessionSummaryItem(
                    key, ev.ResolvedAgentKind, ev.AgentDisplayName, ev.ResolvedSessionTag,
                    IsOnline: false, LastHost: ev.Host, CallCount: 0, LatestTimestamp: ev.Timestamp);
                order.Add(key);
            }
        }

        return order
            .Select(k => map[k] with { CallCount = Math.Max(map[k].CallCount, counts.TryGetValue(k, out var c) ? c : 0) })
            .OrderByDescending(s => s.IsOnline)
            .ThenByDescending(s => s.LatestTimestamp, StringComparer.Ordinal)
            .ToList();
    }

    private static bool IsCollapsiblePoll(AiActivityEvent ev)
    {
        string act = (ev.Action ?? "").ToLowerInvariant();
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

    private Border BuildSessionGroupHeader(string groupKey, AiActivityEvent sample, bool isOnline, int itemCount, bool isCollapsed)
    {
        var bar = new Border
        {
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10, 6, 10, 6),
            Margin = new Thickness(0, 6, 0, 6),
            Cursor = Cursors.Hand,
            UseLayoutRounding = true,
            SnapsToDevicePixels = true
        };
        bar.SetResourceReference(Border.BackgroundProperty, "SubtleFillColorSecondaryBrush");
        AutomationProperties.SetAutomationId(bar, $"AiSessionGroupHeader_{groupKey}");

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var left = new Grid { Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
        left.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        left.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        left.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var chevron = new SymbolIcon(isCollapsed ? SymbolRegular.ChevronRight20 : SymbolRegular.ChevronDown20)
        {
            FontSize = 13,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 6, 0)
        };
        chevron.SetResourceReference(Control.ForegroundProperty, "TextFillColorTertiaryBrush");
        Grid.SetColumn(chevron, 0);
        left.Children.Add(chevron);

        var agentPill = AiCenterUiPrimitives.BuildAgentAttributionPill(
            sample.ResolvedAgentKind, sample.AgentDisplayName, sample.ResolvedSessionTag, isOnline);
        agentPill.Margin = new Thickness(0, 0, 8, 0);
        Grid.SetColumn(agentPill, 1);
        left.Children.Add(agentPill);

        if (!string.IsNullOrWhiteSpace(sample.Host))
        {
            var hostTxt = new System.Windows.Controls.TextBlock
            {
                Text = sample.Host.Trim(),
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                ToolTip = sample.Host.Trim()
            };
            hostTxt.SetResourceReference(FrameworkElement.StyleProperty, "FluentTabularCaptionMutedStyle");
            Grid.SetColumn(hostTxt, 2);
            left.Children.Add(hostTxt);
        }

        Grid.SetColumn(left, 0);
        grid.Children.Add(left);

        var countText = new System.Windows.Controls.TextBlock
        {
            Text = isOnline ? $"在线 · {itemCount} 条" : $"{itemCount} 条",
            VerticalAlignment = VerticalAlignment.Center
        };
        countText.SetResourceReference(FrameworkElement.StyleProperty, "FluentTabularCaptionMutedStyle");
        Grid.SetColumn(countText, 1);
        grid.Children.Add(countText);

        bar.Child = grid;
        bar.MouseLeftButtonUp += (_, _) =>
        {
            if (!_collapsedGroupKeys.Add(groupKey))
                _collapsedGroupKeys.Remove(groupKey);
            RenderActivity(_lastActivitySnapshot);
        };
        return bar;
    }

    private Card BuildActivityEventCard(CollapsedEventItem item, bool showAgentBadge)
    {
        var ev = item.Primary;
        var card = AiCenterUiPrimitives.CreateLayer2Card(new Thickness(14, 10, 14, 10), new Thickness(0, 0, 0, 8));
        AutomationProperties.SetAutomationId(card, $"AiActivityCard_{ev.Id}");

        bool isExecWithCmd = !string.IsNullOrWhiteSpace(ev.Command) &&
                             ev.Action.Contains("exec", StringComparison.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(ev.Command))
            card.ContextMenu = BuildEventContextMenu(ev, isExecWithCmd);

        var rootGrid = new Grid();
        var sp = new StackPanel();
        sp.Children.Add(BuildEventHeaderRow(item, showAgentBadge));

        if (!string.IsNullOrWhiteSpace(ev.Task))
            sp.Children.Add(BuildTaskIntentStrip(ev.Task.Trim()));

        if (!string.IsNullOrWhiteSpace(ev.Command))
        {
            sp.Children.Add(AiCenterUiPrimitives.BuildCommandCodeBox(
                ev.Command, new Thickness(9, 6, 9, 6), new Thickness(0, 6, 0, 0), wrap: false, "AiCommandCodeBox"));
        }

        if (!string.IsNullOrWhiteSpace(ev.ResultSummary))
        {
            var summaryBlock = new System.Windows.Controls.TextBlock
            {
                Text = ev.ResultSummary,
                TextTrimming = TextTrimming.CharacterEllipsis,
                ToolTip = ev.ResultSummary,
                Margin = new Thickness(0, 5, 0, 0)
            };
            summaryBlock.SetResourceReference(FrameworkElement.StyleProperty, "FluentCaptionStyle");
            sp.Children.Add(summaryBlock);
        }

        if (!string.IsNullOrWhiteSpace(ev.ResultPreview))
            AppendCollapsiblePreview(sp, ev.ResultPreview);

        rootGrid.Children.Add(sp);

        if (isExecWithCmd)
            rootGrid.Children.Add(BuildExecHoverOverlay(card, ev));

        card.Content = rootGrid;
        return card;
    }

    private ContextMenu BuildEventContextMenu(AiActivityEvent ev, bool isExecWithCmd)
    {
        var ctx = new ContextMenu();
        var copyItem = new System.Windows.Controls.MenuItem { Header = "复制命令" };
        copyItem.Click += (_, _) =>
        {
            try { Clipboard.SetText(ev.Command); ToastRequested?.Invoke("已复制命令到剪贴板"); }
            catch { }
        };
        ctx.Items.Add(copyItem);

        if (isExecWithCmd)
        {
            var bookmarkItem = new System.Windows.Controls.MenuItem { Header = "收藏为原子指令" };
            bookmarkItem.Click += async (_, _) => await BookmarkEventCommandAsync(ev);
            ctx.Items.Add(bookmarkItem);

            var l3Item = new System.Windows.Controls.MenuItem { Header = "标记首指令为 L3 高危策略" };
            l3Item.Click += async (_, _) => await MarkEventHighRiskAsync(ev);
            ctx.Items.Add(l3Item);
        }
        return ctx;
    }

    private static Grid BuildEventHeaderRow(CollapsedEventItem item, bool showAgentBadge)
    {
        var ev = item.Primary;
        var topGrid = new Grid();
        topGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        topGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var leftGrid = new Grid { Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
        int colIdx = 0;
        if (showAgentBadge)
        {
            leftGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var agentBadge = AiCenterUiPrimitives.BuildAgentAttributionPill(
                ev.ResolvedAgentKind, ev.AgentDisplayName, ev.ResolvedSessionTag, isOnline: false);
            agentBadge.Margin = new Thickness(0, 0, 7, 0);
            Grid.SetColumn(agentBadge, colIdx++);
            leftGrid.Children.Add(agentBadge);
        }

        leftGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        string titleStr = string.IsNullOrWhiteSpace(ev.Host) ? ev.Action : $"{ev.Action} · {ev.Host.Trim()}";
        var actionTitle = new System.Windows.Controls.TextBlock
        {
            Text = titleStr,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            ToolTip = titleStr
        };
        actionTitle.SetResourceReference(FrameworkElement.StyleProperty, "FluentTabularBodyStrongStyle");
        Grid.SetColumn(actionTitle, colIdx);
        leftGrid.Children.Add(actionTitle);
        Grid.SetColumn(leftGrid, 0);
        topGrid.Children.Add(leftGrid);

        var right = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        if (item.RepeatCount > 1)
        {
            var repPill = AiCenterUiPrimitives.BuildNeutralTagPill($"×{item.RepeatCount}", tabular: true, bold: true);
            repPill.Margin = new Thickness(0, 0, 6, 0);
            right.Children.Add(repPill);
        }

        right.Children.Add(AiCenterUiPrimitives.BuildTonePill(
            DisplayFormatters.FormatAiStatusLabel(ev.Status),
            DisplayFormatters.ResolveAiStatusTone(ev.Status),
            tabular: true));

        string shortTime = FormatShortTimestamp(ev.Timestamp);
        if (!string.IsNullOrEmpty(shortTime))
        {
            var timeTxt = new System.Windows.Controls.TextBlock
            {
                Text = shortTime,
                Margin = new Thickness(6, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            timeTxt.SetResourceReference(FrameworkElement.StyleProperty, "FluentTabularCaptionMutedStyle");
            right.Children.Add(timeTxt);
        }

        if (item.TotalDurationMs is not null)
        {
            var durTxt = new System.Windows.Controls.TextBlock
            {
                Text = $"{item.TotalDurationMs}ms",
                Margin = new Thickness(6, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            durTxt.SetResourceReference(FrameworkElement.StyleProperty, "FluentTabularCaptionMutedStyle");
            right.Children.Add(durTxt);
        }

        Grid.SetColumn(right, 1);
        topGrid.Children.Add(right);
        return topGrid;
    }

    private static Border BuildTaskIntentStrip(string task)
    {
        var taskStrip = new Border
        {
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(8, 4, 8, 4),
            Margin = new Thickness(0, 6, 0, 0)
        };
        taskStrip.SetResourceReference(Border.BackgroundProperty, "SubtleFillColorSecondaryBrush");

        var taskRow = new Grid();
        taskRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        taskRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var taskIcon = new SymbolIcon(SymbolRegular.DocumentText20)
        {
            FontSize = 13,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 6, 0)
        };
        taskIcon.SetResourceReference(Control.ForegroundProperty, "TextFillColorSecondaryBrush");
        Grid.SetColumn(taskIcon, 0);
        taskRow.Children.Add(taskIcon);

        var taskBlock = new System.Windows.Controls.TextBlock
        {
            Text = $"任务意图：{task}",
            FontWeight = FontWeights.Medium,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center
        };
        taskBlock.SetResourceReference(FrameworkElement.StyleProperty, "FluentCaptionStyle");
        taskBlock.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextFillColorPrimaryBrush");
        Grid.SetColumn(taskBlock, 1);
        taskRow.Children.Add(taskBlock);

        taskStrip.Child = taskRow;
        return taskStrip;
    }

    private static void AppendCollapsiblePreview(StackPanel sp, string resultPreview)
    {
        var previewBox = AiCenterUiPrimitives.BuildCommandCodeBox(
            resultPreview, new Thickness(9, 7, 9, 7), new Thickness(0, 6, 0, 0), wrap: true, "AiResultPreviewBox");
        previewBox.Visibility = Visibility.Collapsed;

        var togglePreview = new System.Windows.Controls.TextBlock
        {
            Text = "查看返回预览 ▸",
            FontWeight = FontWeights.Medium,
            Margin = new Thickness(0, 5, 0, 0),
            Cursor = Cursors.Hand
        };
        togglePreview.SetResourceReference(FrameworkElement.StyleProperty, "FluentCaptionStyle");
        togglePreview.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "AccentFillColorDefaultBrush");
        togglePreview.MouseLeftButtonUp += (_, _) =>
        {
            bool expand = previewBox.Visibility != Visibility.Visible;
            previewBox.Visibility = expand ? Visibility.Visible : Visibility.Collapsed;
            togglePreview.Text = expand ? "收起返回预览 ▾" : "查看返回预览 ▸";
        };
        sp.Children.Add(togglePreview);
        sp.Children.Add(previewBox);
    }

    private Border BuildExecHoverOverlay(Card card, AiActivityEvent ev)
    {
        var hoverTools = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };
        AutomationProperties.SetAutomationId(hoverTools, $"AiActivityHoverTools_{ev.Id}");

        var btnBookmark = FleetUiPrimitives.CreateSubtleIconButton(SymbolRegular.Add20, "收藏为原子指令");
        btnBookmark.Click += async (_, e) => { e.Handled = true; await BookmarkEventCommandAsync(ev); };
        hoverTools.Children.Add(btnBookmark);

        var btnGuard = FleetUiPrimitives.CreateSubtleIconButton(SymbolRegular.ShieldError20, "标记首指令为 L3 高危策略");
        btnGuard.Click += async (_, e) => { e.Handled = true; await MarkEventHighRiskAsync(ev); };
        hoverTools.Children.Add(btnGuard);

        return FleetUiPrimitives.CreateCardHeaderOverlay(card, hoverTools);
    }

    internal static string FormatShortTimestamp(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        if (DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dto))
            return dto.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        return raw.Length >= 8 ? raw[^8..] : raw;
    }

    private void OnHostFilterChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressHostFilterEvent || HostFilterCombo is null) return;
        if (HostFilterCombo.SelectedItem is not ComboBoxItem item) return;
        string? tag = item.Tag as string;
        _selectedHostFilter = string.IsNullOrWhiteSpace(tag) ? null : tag;
        RenderActivity(_lastActivitySnapshot);
    }

    private void OnFeedModeChanged(object sender, RoutedEventArgs e)
    {
        if (!IsInitialized || ViewModeGrouped is null) return;
        bool grouped = ViewModeGrouped.IsChecked == true;
        if (_groupActivityBySession == grouped) return;
        _groupActivityBySession = grouped;
        RenderActivity(_lastActivitySnapshot);
    }
}
