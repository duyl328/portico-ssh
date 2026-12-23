using System.Diagnostics;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using Portico.Windows.Controls;
using Portico.Windows.Dialogs;
using Portico.Windows.Models;
using Portico.Windows.Services;
using Wpf.Ui.Controls;

namespace Portico.Windows.Views;

public partial class CommandsView : UserControl
{
    private DaemonClient? _client;
    private HostItem? _host;
    private List<HostItem> _hosts = new();
    private List<AtomicCommandItem> _commands = new();
    private List<PlaybookItem> _playbooks = new();
    private List<PolicyRuleItem> _policies = new();
    private readonly HashSet<string> _selectedBatchHostIds = new(StringComparer.Ordinal);
    private bool _batchBarExpanded;
    private string _activeTab = "commands";

    public event Action<string>? ToastRequested;

    public CommandsView()
    {
        InitializeComponent();
        SuggestionsBanner.ToastRequested += msg => ToastRequested?.Invoke(msg);
        SuggestionsBanner.SuggestionAccepted += RefreshAsync;
        UpdateTabUi();
        UpdatePolicyScopeInputs();
    }

    public void Attach(DaemonClient client)
    {
        _client = client;
        SuggestionsBanner.Attach(client);
    }

    public void SetHost(HostItem? host)
    {
        _host = host;
        SyncHostPickerSelection();
    }

    public void SetHosts(List<HostItem> hosts, HostItem? preferred = null)
    {
        _hosts = hosts;
        HostPicker.ItemsSource = null;
        HostPicker.ItemsSource = _hosts;
        if (preferred is not null) _host = preferred;
        else if (_host is null || !_hosts.Any(h => h.Id == _host.Id)) _host = _hosts.FirstOrDefault();
        SyncHostPickerSelection();

        var validIds = _hosts.Select(h => h.Id).ToHashSet(StringComparer.Ordinal);
        _selectedBatchHostIds.RemoveWhere(id => !validIds.Contains(id));
        RenderBatchHostCheckboxes();
        RefreshPolicyScopeHostOptions();
    }

    private void SyncHostPickerSelection()
    {
        if (_host is not null && _hosts.Count > 0)
        {
            var match = _hosts.FirstOrDefault(h => h.Id == _host.Id);
            if (match is not null) HostPicker.SelectedItem = match;
        }
    }

    private void RefreshPolicyScopeHostOptions()
    {
        if (!IsInitialized || PolicyScopeHostCombo is null) return;
        string currentText = PolicyScopeHostCombo.Text ?? "";
        PolicyScopeHostCombo.Items.Clear();
        foreach (var h in _hosts)
            PolicyScopeHostCombo.Items.Add(h.Name);
        if (!string.IsNullOrWhiteSpace(currentText))
            PolicyScopeHostCombo.Text = currentText;
        else if (_host is not null)
            PolicyScopeHostCombo.Text = _host.Name;
        else if (_hosts.Count > 0)
            PolicyScopeHostCombo.SelectedIndex = 0;
    }

    private void RenderBatchHostCheckboxes()
    {
        if (!IsInitialized || BatchHostsWrap is null) return;
        BatchHostsWrap.Children.Clear();
        if (_hosts.Count == 0)
        {
            var empty = new System.Windows.Controls.TextBlock
            {
                Text = "暂无可用主机",
                FontSize = 11.5
            };
            empty.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextTertiaryBrush");
            BatchHostsWrap.Children.Add(empty);
            UpdateBatchSummaryUi();
            return;
        }

        foreach (var host in _hosts)
        {
            var content = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            var nameLbl = new System.Windows.Controls.TextBlock
            {
                Text = host.Name,
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 5, 0)
            };
            nameLbl.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextPrimaryBrush");
            content.Children.Add(nameLbl);
            content.Children.Add(HostTierBadgeFactory.Create(host.EffectiveTier, compact: true));

            var cb = new CheckBox
            {
                Content = content,
                Tag = host.Id,
                IsChecked = _selectedBatchHostIds.Contains(host.Id),
                Margin = new Thickness(0, 0, 14, 6),
                VerticalContentAlignment = VerticalAlignment.Center
            };
            cb.Checked += (_, _) =>
            {
                _selectedBatchHostIds.Add(host.Id);
                UpdateBatchSummaryUi();
            };
            cb.Unchecked += (_, _) =>
            {
                _selectedBatchHostIds.Remove(host.Id);
                UpdateBatchSummaryUi();
            };
            BatchHostsWrap.Children.Add(cb);
        }

        UpdateBatchSummaryUi();
    }

    private void UpdateBatchSummaryUi()
    {
        if (!IsInitialized || TxtBatchSummary is null || BtnBatchHostToggle is null) return;
        int count = _selectedBatchHostIds.Count;
        TxtBatchSummary.Text = count > 0
            ? $"已勾选 {count}/{_hosts.Count} 台主机"
            : "未勾选 · 默认单机";
        BtnBatchHostToggle.Content = count > 0 ? $"批量 ({count})" : "批量选择";
        BtnBatchHostToggle.Appearance = count > 0 ? ControlAppearance.Primary : ControlAppearance.Secondary;
    }

    private List<HostItem> ResolveTargetHosts()
    {
        if (_selectedBatchHostIds.Count > 0)
        {
            var list = _hosts.Where(h => _selectedBatchHostIds.Contains(h.Id)).ToList();
            if (list.Count > 0) return list;
        }
        return _host is not null ? [_host] : [];
    }

    public void LoadFixture(List<AtomicCommandItem> cmds, List<PlaybookItem> playbooks, List<PolicyRuleItem> rules)
    {
        _commands = cmds;
        _playbooks = playbooks;
        _policies = rules;
        RenderCommands(cmds);
        RenderPlaybooks(playbooks);
        RenderPolicies(rules);
    }

    public void LoadSuggestionsFixture(List<CommandSuggestionItem> suggestions)
    {
        SuggestionsBanner.SetSuggestions(suggestions);
    }

    public async Task RefreshAsync()
    {
        if (_client is null) return;
        await SuggestionsBanner.RefreshAsync();
        try
        {
            _commands = await _client.CallAsync<List<AtomicCommandItem>>("cmd.list");
            RenderCommands(_commands);
        }
        catch { }

        try
        {
            _playbooks = await _client.CallAsync<List<PlaybookItem>>("cmd.playbook_list");
            RenderPlaybooks(_playbooks);
        }
        catch { }

        try
        {
            _policies = await _client.CallAsync<List<PolicyRuleItem>>("cmd.policy_list");
            RenderPolicies(_policies);
        }
        catch { }
    }

    private void RenderCommands(List<AtomicCommandItem> cmds)
    {
        CommandsPanel.Children.Clear();
        TabCommands.Content = $"原子指令 ({cmds.Count})";
        if (cmds.Count == 0)
        {
            CommandsPanel.Children.Add(BuildEmptyCard("尚未保存原子指令。点击右上角「新建指令」添加人与 AI 共享的可复用运维模板。"));
            return;
        }

        foreach (var cmd in cmds)
        {
            var card = CreateItemCard();
            var dock = new DockPanel();

            var btns = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            var btnRun = new Wpf.Ui.Controls.Button
            {
                Content = "执行",
                Appearance = ControlAppearance.Primary,
                Padding = new Thickness(11, 4, 11, 4),
                FontSize = 11.5,
                Margin = new Thickness(0, 0, 6, 0)
            };
            btnRun.Click += async (_, _) => await RunAtomicAsync(cmd);

            var btnEdit = new Wpf.Ui.Controls.Button
            {
                Content = "编辑",
                Appearance = ControlAppearance.Secondary,
                Padding = new Thickness(9, 4, 9, 4),
                FontSize = 11.5,
                Margin = new Thickness(0, 0, 6, 0)
            };
            btnEdit.Click += async (_, _) => await EditCommandAsync(cmd);

            var btnDel = new Wpf.Ui.Controls.Button
            {
                Content = "删除",
                Appearance = ControlAppearance.Secondary,
                Padding = new Thickness(9, 4, 9, 4),
                FontSize = 11.5
            };
            btnDel.SetResourceReference(Control.ForegroundProperty, "BadgeDangerFgBrush");
            btnDel.Click += async (_, _) => await RemoveCommandAsync(cmd);

            btns.Children.Add(btnRun);
            btns.Children.Add(btnEdit);
            btns.Children.Add(btnDel);
            DockPanel.SetDock(btns, Dock.Right);
            dock.Children.Add(btns);

            var sp = new StackPanel { Margin = new Thickness(0, 0, 14, 0) };
            var top = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            var title = new System.Windows.Controls.TextBlock
            {
                Text = cmd.Name,
                FontFamily = (FontFamily)FindResource("DisplayFont"),
                FontWeight = FontWeights.SemiBold,
                FontSize = 13.5,
                VerticalAlignment = VerticalAlignment.Center
            };
            title.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextPrimaryBrush");
            top.Children.Add(title);
            top.Children.Add(BuildRiskPill(cmd.RiskLevel));
            sp.Children.Add(top);

            var cmdBlock = new System.Windows.Controls.TextBlock
            {
                Text = cmd.CommandTemplate,
                FontFamily = (FontFamily)FindResource("MonoFont"),
                FontSize = 11.5,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(0, 5, 0, 2),
                ToolTip = cmd.CommandTemplate
            };
            cmdBlock.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextBodyBrush");
            sp.Children.Add(cmdBlock);

            if (!string.IsNullOrWhiteSpace(cmd.Description))
            {
                var descBlock = new System.Windows.Controls.TextBlock
                {
                    Text = cmd.Description,
                    FontSize = 12,
                    TextTrimming = TextTrimming.CharacterEllipsis
                };
                descBlock.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextSecondaryBrush");
                sp.Children.Add(descBlock);
            }

            dock.Children.Add(sp);
            card.Content = dock;
            CommandsPanel.Children.Add(card);
        }
    }

    private void RenderPlaybooks(List<PlaybookItem> playbooks)
    {
        PlaybooksPanel.Children.Clear();
        TabPlaybooks.Content = $"组合流程 ({playbooks.Count})";
        if (playbooks.Count == 0)
        {
            PlaybooksPanel.Children.Add(BuildEmptyCard("尚未配置组合流程（Playbook）。可将多条原子指令串成标准诊断或发布步骤。"));
            return;
        }

        foreach (var pb in playbooks)
        {
            var card = CreateItemCard();
            var dock = new DockPanel();

            var pbBtns = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            var btnRunPb = new Wpf.Ui.Controls.Button
            {
                Content = "执行",
                Appearance = ControlAppearance.Primary,
                Padding = new Thickness(11, 4, 11, 4),
                FontSize = 11.5,
                Margin = new Thickness(0, 0, 6, 0)
            };
            btnRunPb.Click += async (_, _) => await RunPlaybookAsync(pb);

            var btnEditPb = new Wpf.Ui.Controls.Button
            {
                Content = "编辑",
                Appearance = ControlAppearance.Secondary,
                Padding = new Thickness(9, 4, 9, 4),
                FontSize = 11.5,
                Margin = new Thickness(0, 0, 6, 0)
            };
            btnEditPb.Click += async (_, _) => await EditPlaybookAsync(pb);

            var btnDel = new Wpf.Ui.Controls.Button
            {
                Content = "删除",
                Appearance = ControlAppearance.Secondary,
                Padding = new Thickness(9, 4, 9, 4),
                FontSize = 11.5
            };
            btnDel.SetResourceReference(Control.ForegroundProperty, "BadgeDangerFgBrush");
            btnDel.Click += async (_, _) => await RemovePlaybookAsync(pb);

            pbBtns.Children.Add(btnRunPb);
            pbBtns.Children.Add(btnEditPb);
            pbBtns.Children.Add(btnDel);
            DockPanel.SetDock(pbBtns, Dock.Right);
            dock.Children.Add(pbBtns);

            var sp = new StackPanel { Margin = new Thickness(0, 0, 14, 0) };
            var titleRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            var title = new System.Windows.Controls.TextBlock
            {
                Text = pb.Name,
                FontFamily = (FontFamily)FindResource("DisplayFont"),
                FontWeight = FontWeights.SemiBold,
                FontSize = 13.5,
                VerticalAlignment = VerticalAlignment.Center
            };
            title.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextPrimaryBrush");
            titleRow.Children.Add(title);

            var stepCountPill = new Border
            {
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(6, 2, 6, 2),
                Margin = new Thickness(8, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            stepCountPill.SetResourceReference(Border.BackgroundProperty, "LatencyPillBgBrush");
            var stepCountText = new System.Windows.Controls.TextBlock
            {
                Text = $"{pb.Steps.Count} 步",
                FontSize = 11,
                FontWeight = FontWeights.Medium
            };
            Typography.SetNumeralAlignment(stepCountText, FontNumeralAlignment.Tabular);
            stepCountText.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "LatencyPillFgBrush");
            stepCountPill.Child = stepCountText;
            titleRow.Children.Add(stepCountPill);
            sp.Children.Add(titleRow);

            if (!string.IsNullOrWhiteSpace(pb.Description))
            {
                var desc = new System.Windows.Controls.TextBlock
                {
                    Text = pb.Description,
                    FontSize = 12,
                    Margin = new Thickness(0, 4, 0, 0)
                };
                desc.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextSecondaryBrush");
                sp.Children.Add(desc);
            }

            if (pb.Steps.Count > 0)
            {
                string stepSummary = string.Join(" → ", pb.Steps.Select(s =>
                    _commands.FirstOrDefault(c => c.Id == s.CommandId)?.Name ?? s.CommandId));
                var stepsBlock = new System.Windows.Controls.TextBlock
                {
                    Text = stepSummary,
                    FontSize = 11.5,
                    Margin = new Thickness(0, 4, 0, 0),
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    ToolTip = stepSummary
                };
                stepsBlock.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextTertiaryBrush");
                sp.Children.Add(stepsBlock);
            }

            dock.Children.Add(sp);
            card.Content = dock;
            PlaybooksPanel.Children.Add(card);
        }
    }

    private void RenderPolicies(List<PolicyRuleItem> rules)
    {
        PoliciesPanel.Children.Clear();
        TabPolicies.Content = $"安全策略 ({rules.Count})";
        if (rules.Count == 0)
        {
            PoliciesPanel.Children.Add(BuildEmptyCard("暂无自定义策略规则（内置 L1/L2/L3 风险分析器已启用）。可在上方快捷栏按 5 级作用域与执行动作添加规则。"));
            return;
        }

        var ordered = rules
            .OrderByDescending(r => r.EffectiveScope.Specificity)
            .ThenBy(r => r.Pattern, StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (var r in ordered)
        {
            var card = CreateItemCard();
            var dock = new DockPanel();

            var btnDel = new Wpf.Ui.Controls.Button
            {
                Content = "删除",
                Appearance = ControlAppearance.Secondary,
                Padding = new Thickness(9, 4, 9, 4),
                FontSize = 11.5,
                VerticalAlignment = VerticalAlignment.Center
            };
            btnDel.SetResourceReference(Control.ForegroundProperty, "BadgeDangerFgBrush");
            btnDel.Click += async (_, _) => await RemovePolicyAsync(r);
            DockPanel.SetDock(btnDel, Dock.Right);
            dock.Children.Add(btnDel);

            var sp = new StackPanel { Margin = new Thickness(0, 0, 14, 0) };
            var top = new WrapPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

            var patternBlock = new System.Windows.Controls.TextBlock
            {
                Text = r.Pattern,
                FontFamily = (FontFamily)FindResource("MonoFont"),
                FontSize = 12.5,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center
            };
            patternBlock.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextPrimaryBrush");
            top.Children.Add(patternBlock);

            // Scope pill (5-level: global / tier / group / tag / host)
            top.Children.Add(BuildScopePill(r.EffectiveScope));

            // Effect semantic pill
            string effectiveEffect = string.IsNullOrWhiteSpace(r.Effect)
                ? (r.RiskLevel.Contains("read", StringComparison.OrdinalIgnoreCase) ? PolicyEffectHelper.Allow : PolicyEffectHelper.Ask)
                : PolicyEffectHelper.Normalize(r.Effect);
            top.Children.Add(BuildEffectPill(effectiveEffect));

            // Risk level pill
            top.Children.Add(BuildRiskPill(r.RiskLevel));
            sp.Children.Add(top);

            if (!string.IsNullOrWhiteSpace(r.Reason))
            {
                var reasonBlock = new System.Windows.Controls.TextBlock
                {
                    Text = r.Reason,
                    FontSize = 12,
                    Margin = new Thickness(0, 4, 0, 0),
                    TextWrapping = TextWrapping.Wrap
                };
                reasonBlock.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextSecondaryBrush");
                sp.Children.Add(reasonBlock);
            }

            dock.Children.Add(sp);
            card.Content = dock;
            PoliciesPanel.Children.Add(card);
        }
    }

    private static Border BuildScopePill(PolicyScopeModel scope)
    {
        string type = (scope.Type ?? "global").ToLowerInvariant();
        (string bgKey, string fgKey) = type switch
        {
            "host" => ("LatencyPillBgBrush", "NavAccentBarBrush"),
            "tag" => ("HandoverSoftBrush", "HandoverBrush"),
            "group" => ("LatencyPillBgBrush", "GpuAccentBrush"),
            "tier" => ("BadgeWarnBgBrush", "BadgeWarnFgBrush"),
            _ => ("LatencyPillBgBrush", "LatencyPillFgBrush")
        };

        var pill = new Border
        {
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(6, 2, 6, 2),
            Margin = new Thickness(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        pill.SetResourceReference(Border.BackgroundProperty, bgKey);

        var lbl = new System.Windows.Controls.TextBlock
        {
            Text = scope.DisplayLabel,
            FontSize = 10.5,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        lbl.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, fgKey);
        pill.Child = lbl;
        return pill;
    }

    private static Border BuildEffectPill(string effect)
    {
        string normalized = PolicyEffectHelper.Normalize(effect);
        (string bgKey, string fgKey) = normalized switch
        {
            PolicyEffectHelper.Allow => ("BadgeSuccessBgBrush", "BadgeSuccessFgBrush"),
            PolicyEffectHelper.CountdownAuto => ("BadgeWarnBgBrush", "BadgeWarnFgBrush"),
            PolicyEffectHelper.HandoverOnly => ("HandoverSoftBrush", "HandoverBrush"),
            PolicyEffectHelper.Deny => ("BadgeDangerBgBrush", "BadgeDangerFgBrush"),
            _ => ("LatencyPillBgBrush", "LatencyPillFgBrush")
        };

        var pill = new Border
        {
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(6, 2, 6, 2),
            Margin = new Thickness(6, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        pill.SetResourceReference(Border.BackgroundProperty, bgKey);

        var lbl = new System.Windows.Controls.TextBlock
        {
            Text = PolicyEffectHelper.DisplayName(normalized),
            FontSize = 10.5,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        lbl.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, fgKey);
        pill.Child = lbl;
        return pill;
    }

    private static Card CreateItemCard()
    {
        var card = new Card
        {
            Padding = new Thickness(16, 12, 16, 12),
            Margin = new Thickness(0, 0, 0, 8),
            BorderThickness = new Thickness(1),
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Stretch,
            UseLayoutRounding = true,
            SnapsToDevicePixels = true
        };
        card.SetResourceReference(Control.BackgroundProperty, "CardSurfaceBgBrush");
        card.SetResourceReference(Control.BorderBrushProperty, "CardOutlineBrush");
        card.MouseEnter += (_, _) => card.SetResourceReference(Control.BorderBrushProperty, "CardOutlineHoverBrush");
        card.MouseLeave += (_, _) => card.SetResourceReference(Control.BorderBrushProperty, "CardOutlineBrush");
        return card;
    }

    private static Card BuildEmptyCard(string message)
    {
        var card = new Card
        {
            Padding = new Thickness(20, 24, 20, 24),
            BorderThickness = new Thickness(1),
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Stretch
        };
        card.SetResourceReference(Control.BackgroundProperty, "CardSurfaceBgBrush");
        card.SetResourceReference(Control.BorderBrushProperty, "CardOutlineBrush");

        var tb = new System.Windows.Controls.TextBlock
        {
            Text = message,
            FontSize = 12.5,
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        tb.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextTertiaryBrush");
        card.Content = tb;
        return card;
    }

    private static Border BuildRiskPill(string riskLevel)
    {
        bool isHigh = riskLevel.Contains("high", StringComparison.OrdinalIgnoreCase);
        bool isRead = riskLevel.Contains("read", StringComparison.OrdinalIgnoreCase);

        var pill = new Border
        {
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(6, 2, 6, 2),
            Margin = new Thickness(6, 0, 0, 0),
            BorderThickness = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Center
        };

        if (isRead)
        {
            pill.SetResourceReference(Border.BackgroundProperty, "LatencyPillBgBrush");
            var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            var dot = new Ellipse
            {
                Width = 5,
                Height = 5,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 4.5, 0)
            };
            dot.SetResourceReference(Shape.FillProperty, "StatusOnlineBrush");
            row.Children.Add(dot);

            var lbl = new System.Windows.Controls.TextBlock
            {
                Text = "L1 只读",
                FontSize = 10.5,
                FontWeight = FontWeights.Medium,
                VerticalAlignment = VerticalAlignment.Center
            };
            lbl.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "LatencyPillFgBrush");
            row.Children.Add(lbl);
            pill.Child = row;
            return pill;
        }

        pill.SetResourceReference(Border.BackgroundProperty, isHigh ? "BadgeDangerBgBrush" : "BadgeWarnBgBrush");
        var text = new System.Windows.Controls.TextBlock
        {
            Text = isHigh ? "L3 高危" : "L2 受控",
            FontSize = 10.5,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        text.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, isHigh ? "BadgeDangerFgBrush" : "BadgeWarnFgBrush");
        pill.Child = text;
        return pill;
    }

    private static Border BuildStatusPill(string label, string tone)
    {
        (string bgKey, string fgKey) = tone switch
        {
            "success" => ("BadgeSuccessBgBrush", "BadgeSuccessFgBrush"),
            "warning" => ("BadgeWarnBgBrush", "BadgeWarnFgBrush"),
            "handover" => ("HandoverSoftBrush", "HandoverBrush"),
            "danger" => ("BadgeDangerBgBrush", "BadgeDangerFgBrush"),
            _ => ("LatencyPillBgBrush", "LatencyPillFgBrush")
        };

        var pill = new Border
        {
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(6, 1.5, 6, 1.5),
            VerticalAlignment = VerticalAlignment.Center
        };
        pill.SetResourceReference(Border.BackgroundProperty, bgKey);

        var lbl = new System.Windows.Controls.TextBlock
        {
            Text = label,
            FontSize = 10.5,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        Typography.SetNumeralAlignment(lbl, FontNumeralAlignment.Tabular);
        lbl.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, fgKey);
        pill.Child = lbl;
        return pill;
    }

    private void UpdateTabUi()
    {
        if (!IsInitialized || TabCommands is null || CommandsScroll is null || PlaybooksScroll is null || PoliciesScroll is null) return;
        _activeTab = TabPolicies.IsChecked == true ? "policies"
            : TabPlaybooks.IsChecked == true ? "playbooks" : "commands";

        CommandsScroll.Visibility = _activeTab == "commands" ? Visibility.Visible : Visibility.Collapsed;
        PlaybooksScroll.Visibility = _activeTab == "playbooks" ? Visibility.Visible : Visibility.Collapsed;
        PoliciesScroll.Visibility = _activeTab == "policies" ? Visibility.Visible : Visibility.Collapsed;
        PolicyQuickAddBar.Visibility = _activeTab == "policies" ? Visibility.Visible : Visibility.Collapsed;

        bool showHost = _activeTab != "policies";
        TxtTargetHostLabel.Visibility = showHost ? Visibility.Visible : Visibility.Collapsed;
        HostPicker.Visibility = showHost ? Visibility.Visible : Visibility.Collapsed;
        BtnBatchHostToggle.Visibility = showHost ? Visibility.Visible : Visibility.Collapsed;
        BatchHostBar.Visibility = showHost && _batchBarExpanded ? Visibility.Visible : Visibility.Collapsed;

        BtnPrimaryAction.Content = _activeTab switch
        {
            "playbooks" => "新建流程",
            "policies" => "弹窗新建",
            _ => "新建指令"
        };
    }

    private void UpdatePolicyScopeInputs()
    {
        if (!IsInitialized || PolicyScopeCombo is null) return;
        string scopeType = (PolicyScopeCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "global";

        PolicyScopeTierCombo.Visibility = scopeType == "tier" ? Visibility.Visible : Visibility.Collapsed;
        PolicyScopeHostCombo.Visibility = scopeType == "host" ? Visibility.Visible : Visibility.Collapsed;
        PolicyScopeValueBox.Visibility = scopeType is "group" or "tag" ? Visibility.Visible : Visibility.Collapsed;

        if (scopeType == "group")
            PolicyScopeValueBox.PlaceholderText = "输入主机分组名（如 Workstations / prod）";
        else if (scopeType == "tag")
            PolicyScopeValueBox.PlaceholderText = "输入主机标签（如 gpu，无需 #）";

        TxtPolicyScopeHint.Text = scopeType switch
        {
            "tier" => "按主机安全分级生效（DEV / STG / PROD / HW / RO）",
            "group" => "按主机所属分组名称匹配",
            "tag" => "按主机标签匹配（优先级高于分组与分级）",
            "host" => "仅针对指定主机生效（最高优先级）",
            _ => "生效优先级：主机 > 标签 > 分组 > 分级 > 全局"
        };
    }

    private void OnPolicyScopeChanged(object sender, SelectionChangedEventArgs e) => UpdatePolicyScopeInputs();

    private void OnToggleBatchHostBarClick(object sender, RoutedEventArgs e)
    {
        _batchBarExpanded = !_batchBarExpanded;
        UpdateTabUi();
    }

    private void OnBatchSelectAllClick(object sender, RoutedEventArgs e)
    {
        _selectedBatchHostIds.Clear();
        foreach (var h in _hosts)
            _selectedBatchHostIds.Add(h.Id);
        RenderBatchHostCheckboxes();
    }

    private void OnBatchClearClick(object sender, RoutedEventArgs e)
    {
        _selectedBatchHostIds.Clear();
        RenderBatchHostCheckboxes();
    }

    private void OnSubTabChanged(object sender, RoutedEventArgs e) => UpdateTabUi();

    private void OnHostPickerChanged(object sender, SelectionChangedEventArgs e)
    {
        if (HostPicker.SelectedItem is HostItem h)
            _host = h;
    }

    public static Dictionary<string, object?> BuildAtomicRunPayload(string hostId, string commandName, Dictionary<string, string> paramMap) =>
        new()
        {
            ["host"] = hostId,
            ["command"] = commandName,
            ["params"] = paramMap
        };

    public static Dictionary<string, object?> BuildPlaybookPayload(string name, string description, List<string> stepRefs, string? queryId = null)
    {
        var payload = new Dictionary<string, object?>
        {
            ["name"] = name,
            ["description"] = description,
            ["steps"] = stepRefs
        };
        if (!string.IsNullOrWhiteSpace(queryId))
            payload["query"] = queryId;
        return payload;
    }

    private sealed record HostExecResult(
        HostItem Host,
        string Status,
        bool IsSuccess,
        int? ExitCode,
        long DurationMs,
        string Output);

    private async Task RunAtomicAsync(AtomicCommandItem cmd)
    {
        var targets = ResolveTargetHosts();
        if (_client is null || targets.Count == 0)
        {
            ToastRequested?.Invoke("请先在右上角选择要执行的主机");
            return;
        }

        var paramMap = new Dictionary<string, string>();
        foreach (var p in cmd.Params)
        {
            var dlg = new TextPromptDialog($"参数：{p.Name}", p.Description ?? $"请输入 {p.Name} 的值:", p.DefaultValue ?? "");
            if (dlg.ShowDialog() != true) return;
            paramMap[p.Name] = dlg.Value.Trim();
        }

        BatchResultsPanel.Children.Clear();
        LegacyOutputBorder.Visibility = Visibility.Collapsed;
        BatchResultsScroll.Visibility = Visibility.Visible;
        OutputCard.Visibility = Visibility.Visible;

        bool isBatch = targets.Count > 1;
        TxtOutputTitle.Text = isBatch
            ? $"批量执行 · {cmd.Name} · 进行中 (0/{targets.Count})…"
            : $"执行输出 · {cmd.Name} @ {targets[0].Name} · 执行中…";

        var results = new HostExecResult?[targets.Count];
        int completed = 0;

        using var sem = new SemaphoreSlim(4);
        var tasks = targets.Select(async (target, idx) =>
        {
            await sem.WaitAsync();
            var sw = Stopwatch.StartNew();
            try
            {
                JsonNode? res = await _client.CallRawAsync("ai.run_atomic",
                    BuildAtomicRunPayload(target.Id, cmd.Name, paramMap),
                    TimeSpan.FromSeconds(45));
                sw.Stop();

                string status = res?["status"]?.GetValue<string>() ?? "ok";
                int? exitCode = res?["exit_code"]?.GetValue<int?>();
                long durationMs = res?["duration_ms"]?.GetValue<long?>() ?? sw.ElapsedMilliseconds;
                var lines = res?["lines"]?.AsArray()?.Select(x => DisplayFormatters.StripAnsi(x?.GetValue<string>() ?? "")) ?? Array.Empty<string>();
                string body = string.Join("\r\n", lines);
                if (string.IsNullOrWhiteSpace(body) && status is "pending_approval" or "handed_over" or "rejected" or "error" or "failed")
                    body = $"[{DisplayFormatters.FormatAiStatusLabel(status)}] {res?["error"]?.GetValue<string>() ?? "已转入安全审批/终端处理流程"}";
                else if (string.IsNullOrWhiteSpace(body))
                    body = "(无标准输出)";

                bool ok = status.Equals("ok", StringComparison.OrdinalIgnoreCase) && (exitCode is null || exitCode == 0);
                results[idx] = new HostExecResult(target, status, ok, exitCode, durationMs, body);
            }
            catch (Exception ex)
            {
                sw.Stop();
                results[idx] = new HostExecResult(target, "error", false, null, sw.ElapsedMilliseconds, ex.Message);
            }
            finally
            {
                sem.Release();
                int done = Interlocked.Increment(ref completed);
                Dispatcher.Invoke(() =>
                {
                    if (isBatch)
                        TxtOutputTitle.Text = $"批量执行 · {cmd.Name} · 进行中 ({done}/{targets.Count})…";
                });
            }
        }).ToArray();

        await Task.WhenAll(tasks);

        var finalResults = results.Where(r => r is not null).Cast<HostExecResult>().ToList();
        int okCount = finalResults.Count(r => r.IsSuccess);
        bool defaultExpanded = finalResults.Count <= 3;

        BatchResultsPanel.Children.Clear();
        foreach (var r in finalResults)
            BatchResultsPanel.Children.Add(BuildHostExecResultCard(r, defaultExpanded || !r.IsSuccess));

        if (isBatch)
        {
            TxtOutputTitle.Text = $"批量执行 · {cmd.Name} · 成功 {okCount}/{finalResults.Count}";
            ToastRequested?.Invoke($"批量执行「{cmd.Name}」完成：成功 {okCount}/{finalResults.Count}");
        }
        else if (finalResults.Count == 1)
        {
            var single = finalResults[0];
            RunOutputBox.Text = single.Output;
            TxtOutputTitle.Text = $"执行输出 · {cmd.Name} @ {single.Host.Name} · {DisplayFormatters.FormatAiStatusLabel(single.Status)}";
            ToastRequested?.Invoke($"已在 {single.Host.Name} 执行「{cmd.Name}」（{DisplayFormatters.FormatAiStatusLabel(single.Status)}）");
        }
    }

    private Border BuildHostExecResultCard(HostExecResult result, bool expandedByDefault)
    {
        var outer = new Border
        {
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            Margin = new Thickness(0, 0, 0, 8),
            Padding = new Thickness(12, 9, 12, 9)
        };
        outer.SetResourceReference(Border.BackgroundProperty, "CanvasSurfaceBgBrush");
        outer.SetResourceReference(Border.BorderBrushProperty, result.IsSuccess ? "CardOutlineBrush" : "BadgeDangerFgBrush");

        var root = new StackPanel();
        var header = new DockPanel { Cursor = Cursors.Hand };

        var rightMeta = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        string statusText = result.IsSuccess ? "成功" : DisplayFormatters.FormatAiStatusLabel(result.Status);
        string statusTone = result.IsSuccess ? "success" : DisplayFormatters.ResolveAiStatusTone(result.Status);
        if (!result.IsSuccess && statusTone == "success")
            statusTone = "danger";
        rightMeta.Children.Add(BuildStatusPill(statusText, statusTone));

        if (result.ExitCode is not null)
        {
            var exitPill = BuildStatusPill($"exit {result.ExitCode}", result.ExitCode == 0 ? "muted" : "danger");
            exitPill.Margin = new Thickness(6, 0, 0, 0);
            rightMeta.Children.Add(exitPill);
        }

        var durTxt = new System.Windows.Controls.TextBlock
        {
            Text = $"{result.DurationMs}ms",
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 8, 0)
        };
        Typography.SetNumeralAlignment(durTxt, FontNumeralAlignment.Tabular);
        durTxt.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextTertiaryBrush");
        rightMeta.Children.Add(durTxt);

        var toggleArrow = new System.Windows.Controls.TextBlock
        {
            Text = expandedByDefault ? "▾" : "▸",
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center
        };
        toggleArrow.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextSecondaryBrush");
        rightMeta.Children.Add(toggleArrow);

        DockPanel.SetDock(rightMeta, Dock.Right);
        header.Children.Add(rightMeta);

        var leftInfo = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var hostTxt = new System.Windows.Controls.TextBlock
        {
            Text = result.Host.Name,
            FontFamily = (FontFamily)FindResource("DisplayFont"),
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 6, 0)
        };
        hostTxt.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextPrimaryBrush");
        leftInfo.Children.Add(hostTxt);
        leftInfo.Children.Add(HostTierBadgeFactory.Create(result.Host.EffectiveTier, compact: true));
        header.Children.Add(leftInfo);
        root.Children.Add(header);

        var outContainer = new Border
        {
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(10, 7, 10, 7),
            Margin = new Thickness(0, 8, 0, 0),
            Visibility = expandedByDefault ? Visibility.Visible : Visibility.Collapsed
        };
        outContainer.SetResourceReference(Border.BackgroundProperty, "TerminalBgBrush");
        var outBox = new System.Windows.Controls.TextBox
        {
            Text = result.Output,
            IsReadOnly = true,
            TextWrapping = TextWrapping.Wrap,
            MaxHeight = 140,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(0),
            Background = Brushes.Transparent,
            FontFamily = (FontFamily)FindResource("MonoFont"),
            FontSize = 11
        };
        outBox.SetResourceReference(System.Windows.Controls.TextBox.ForegroundProperty, "TerminalFgBrush");
        outContainer.Child = outBox;
        root.Children.Add(outContainer);

        header.MouseLeftButtonUp += (_, _) =>
        {
            bool next = outContainer.Visibility != Visibility.Visible;
            outContainer.Visibility = next ? Visibility.Visible : Visibility.Collapsed;
            toggleArrow.Text = next ? "▾" : "▸";
        };

        outer.Child = root;
        return outer;
    }

    private sealed class PlaybookStepRowUi
    {
        public Border StatusPillHost { get; init; } = null!;
        public System.Windows.Controls.TextBlock MetaText { get; init; } = null!;
        public Border OutputBorder { get; init; } = null!;
        public System.Windows.Controls.TextBox OutputBox { get; init; } = null!;
        public System.Windows.Controls.TextBlock ToggleText { get; init; } = null!;
    }

    private async Task RunPlaybookAsync(PlaybookItem pb)
    {
        var targets = ResolveTargetHosts();
        if (_client is null || targets.Count == 0)
        {
            ToastRequested?.Invoke("请先在右上角选择要执行的主机");
            return;
        }
        if (pb.Steps.Count == 0)
        {
            ToastRequested?.Invoke("该组合流程暂无步骤");
            return;
        }

        BatchResultsPanel.Children.Clear();
        LegacyOutputBorder.Visibility = Visibility.Collapsed;
        BatchResultsScroll.Visibility = Visibility.Visible;
        OutputCard.Visibility = Visibility.Visible;

        bool isBatch = targets.Count > 1;
        TxtOutputTitle.Text = isBatch
            ? $"组合流程 · {pb.Name} · {targets.Count} 台主机（{pb.Steps.Count} 步）· 执行中…"
            : $"组合流程 · {pb.Name} @ {targets[0].Name}（{pb.Steps.Count} 步）· 执行中…";

        var stepRefs = pb.Steps
            .Select(s => _commands.FirstOrDefault(c => c.Id == s.CommandId || c.Name == s.CommandId)?.Name ?? s.CommandId)
            .ToList();

        // Build per-host progress cards up front so users see structured step-by-step progress live
        var hostStepUis = new Dictionary<string, (System.Windows.Controls.TextBlock HostSummary, List<PlaybookStepRowUi> Steps)>();
        foreach (var target in targets)
        {
            var hostCard = new Border
            {
                CornerRadius = new CornerRadius(6),
                BorderThickness = new Thickness(1),
                Margin = new Thickness(0, 0, 0, 8),
                Padding = new Thickness(12, 9, 12, 9)
            };
            hostCard.SetResourceReference(Border.BackgroundProperty, "CanvasSurfaceBgBrush");
            hostCard.SetResourceReference(Border.BorderBrushProperty, "CardOutlineBrush");

            var hostStack = new StackPanel();
            var hostHeader = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
            var hostSummary = new System.Windows.Controls.TextBlock
            {
                Text = $"0/{pb.Steps.Count} 步完成",
                FontSize = 11,
                VerticalAlignment = VerticalAlignment.Center
            };
            Typography.SetNumeralAlignment(hostSummary, FontNumeralAlignment.Tabular);
            hostSummary.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextSecondaryBrush");
            DockPanel.SetDock(hostSummary, Dock.Right);
            hostHeader.Children.Add(hostSummary);

            var left = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            var hName = new System.Windows.Controls.TextBlock
            {
                Text = target.Name,
                FontFamily = (FontFamily)FindResource("DisplayFont"),
                FontSize = 12.5,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 6, 0)
            };
            hName.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextPrimaryBrush");
            left.Children.Add(hName);
            left.Children.Add(HostTierBadgeFactory.Create(target.EffectiveTier, compact: true));
            hostHeader.Children.Add(left);
            hostStack.Children.Add(hostHeader);

            var rows = new List<PlaybookStepRowUi>();
            for (int i = 0; i < pb.Steps.Count; i++)
            {
                var stepRowContainer = new StackPanel { Margin = new Thickness(0, 4, 0, 0) };
                var stepLine = new DockPanel { Cursor = Cursors.Hand };

                var right = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                var metaText = new System.Windows.Controls.TextBlock
                {
                    Text = "",
                    FontSize = 11,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 8, 0)
                };
                Typography.SetNumeralAlignment(metaText, FontNumeralAlignment.Tabular);
                metaText.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextTertiaryBrush");
                right.Children.Add(metaText);

                var pillHost = new Border { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) };
                pillHost.Child = BuildStatusPill("等待中", "muted");
                right.Children.Add(pillHost);

                var toggleTxt = new System.Windows.Controls.TextBlock
                {
                    Text = "▸",
                    FontSize = 11.5,
                    VerticalAlignment = VerticalAlignment.Center,
                    Visibility = Visibility.Collapsed
                };
                toggleTxt.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextSecondaryBrush");
                right.Children.Add(toggleTxt);

                DockPanel.SetDock(right, Dock.Right);
                stepLine.Children.Add(right);

                var stepTitle = new System.Windows.Controls.TextBlock
                {
                    Text = $"[{i + 1}/{pb.Steps.Count}] {stepRefs[i]}",
                    FontFamily = (FontFamily)FindResource("MonoFont"),
                    FontSize = 11.5,
                    VerticalAlignment = VerticalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis
                };
                stepTitle.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextBodyBrush");
                stepLine.Children.Add(stepTitle);

                var outBorder = new Border
                {
                    CornerRadius = new CornerRadius(5),
                    Padding = new Thickness(9, 6, 9, 6),
                    Margin = new Thickness(0, 5, 0, 2),
                    Visibility = Visibility.Collapsed
                };
                outBorder.SetResourceReference(Border.BackgroundProperty, "TerminalBgBrush");
                var outBox = new System.Windows.Controls.TextBox
                {
                    IsReadOnly = true,
                    TextWrapping = TextWrapping.Wrap,
                    MaxHeight = 110,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                    BorderThickness = new Thickness(0),
                    Padding = new Thickness(0),
                    Background = Brushes.Transparent,
                    FontFamily = (FontFamily)FindResource("MonoFont"),
                    FontSize = 11
                };
                outBox.SetResourceReference(System.Windows.Controls.TextBox.ForegroundProperty, "TerminalFgBrush");
                outBorder.Child = outBox;

                stepLine.MouseLeftButtonUp += (_, _) =>
                {
                    if (string.IsNullOrEmpty(outBox.Text)) return;
                    bool next = outBorder.Visibility != Visibility.Visible;
                    outBorder.Visibility = next ? Visibility.Visible : Visibility.Collapsed;
                    toggleTxt.Text = next ? "▾" : "▸";
                };

                stepRowContainer.Children.Add(stepLine);
                stepRowContainer.Children.Add(outBorder);
                hostStack.Children.Add(stepRowContainer);

                rows.Add(new PlaybookStepRowUi
                {
                    StatusPillHost = pillHost,
                    MetaText = metaText,
                    OutputBorder = outBorder,
                    OutputBox = outBox,
                    ToggleText = toggleTxt
                });
            }

            hostCard.Child = hostStack;
            BatchResultsPanel.Children.Add(hostCard);
            hostStepUis[target.Id] = (hostSummary, rows);
        }

        int succeededHosts = 0;
        using var sem = new SemaphoreSlim(4);
        var hostTasks = targets.Select(async target =>
        {
            await sem.WaitAsync();
            try
            {
                var (hostSummary, rows) = hostStepUis[target.Id];
                bool hostFailed = false;
                int finishedSteps = 0;

                for (int i = 0; i < pb.Steps.Count; i++)
                {
                    var step = pb.Steps[i];
                    var rowUi = rows[i];
                    string cmdRef = stepRefs[i];

                    Dispatcher.Invoke(() =>
                    {
                        rowUi.StatusPillHost.Child = BuildStatusPill("执行中…", "warning");
                    });

                    var sw = Stopwatch.StartNew();
                    try
                    {
                        JsonNode? res = await _client.CallRawAsync("ai.run_atomic",
                            BuildAtomicRunPayload(target.Id, cmdRef, new Dictionary<string, string>()),
                            TimeSpan.FromSeconds(45));
                        sw.Stop();

                        string status = res?["status"]?.GetValue<string>() ?? "ok";
                        int? rc = res?["exit_code"]?.GetValue<int?>();
                        long dur = res?["duration_ms"]?.GetValue<long?>() ?? sw.ElapsedMilliseconds;
                        var lines = res?["lines"]?.AsArray()?.Select(x => DisplayFormatters.StripAnsi(x?.GetValue<string>() ?? "")) ?? Array.Empty<string>();
                        string output = string.Join("\r\n", lines);
                        bool stepOk = status.Equals("ok", StringComparison.OrdinalIgnoreCase) && (rc is null || rc == 0);
                        if (string.IsNullOrWhiteSpace(output))
                            output = stepOk ? "(无标准输出)" : (res?["error"]?.GetValue<string>() ?? $"[{DisplayFormatters.FormatAiStatusLabel(status)}]");

                        finishedSteps++;
                        Dispatcher.Invoke(() =>
                        {
                            string lbl = stepOk ? "成功" : DisplayFormatters.FormatAiStatusLabel(status);
                            string tone = stepOk ? "success" : DisplayFormatters.ResolveAiStatusTone(status);
                            if (!stepOk && tone == "success") tone = "danger";
                            rowUi.StatusPillHost.Child = BuildStatusPill(lbl, tone);
                            rowUi.MetaText.Text = rc is not null ? $"exit {rc} · {dur}ms" : $"{dur}ms";
                            rowUi.OutputBox.Text = output;
                            rowUi.ToggleText.Visibility = Visibility.Visible;
                            bool autoExpand = !stepOk || (!isBatch && pb.Steps.Count <= 3);
                            rowUi.OutputBorder.Visibility = autoExpand ? Visibility.Visible : Visibility.Collapsed;
                            rowUi.ToggleText.Text = autoExpand ? "▾" : "▸";
                            hostSummary.Text = $"{finishedSteps}/{pb.Steps.Count} 步完成";
                        });

                        if (!stepOk)
                        {
                            hostFailed = true;
                            if (step.StopOnError)
                            {
                                for (int k = i + 1; k < pb.Steps.Count; k++)
                                {
                                    var skippedUi = rows[k];
                                    Dispatcher.Invoke(() =>
                                    {
                                        skippedUi.StatusPillHost.Child = BuildStatusPill("已跳过", "muted");
                                        skippedUi.MetaText.Text = "stop_on_error";
                                    });
                                }
                                break;
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        sw.Stop();
                        hostFailed = true;
                        Dispatcher.Invoke(() =>
                        {
                            rowUi.StatusPillHost.Child = BuildStatusPill("失败", "danger");
                            rowUi.MetaText.Text = $"{sw.ElapsedMilliseconds}ms";
                            rowUi.OutputBox.Text = ex.Message;
                            rowUi.ToggleText.Visibility = Visibility.Visible;
                            rowUi.OutputBorder.Visibility = Visibility.Visible;
                            rowUi.ToggleText.Text = "▾";
                        });
                        if (step.StopOnError)
                        {
                            for (int k = i + 1; k < pb.Steps.Count; k++)
                            {
                                var skippedUi = rows[k];
                                Dispatcher.Invoke(() =>
                                {
                                    skippedUi.StatusPillHost.Child = BuildStatusPill("已跳过", "muted");
                                    skippedUi.MetaText.Text = "stop_on_error";
                                });
                            }
                            break;
                        }
                    }
                }

                if (!hostFailed)
                    Interlocked.Increment(ref succeededHosts);
            }
            finally
            {
                sem.Release();
            }
        }).ToArray();

        await Task.WhenAll(hostTasks);

        TxtOutputTitle.Text = isBatch
            ? $"组合流程 · {pb.Name} · 成功 {succeededHosts}/{targets.Count} 台主机"
            : $"组合流程 · {pb.Name} @ {targets[0].Name} · {(succeededHosts == 1 ? "全部成功" : "存在失败步骤")}";
        ToastRequested?.Invoke(isBatch
            ? $"组合流程「{pb.Name}」批量执行完成（成功 {succeededHosts}/{targets.Count}）"
            : $"组合流程「{pb.Name}」执行完成");
    }

    private async Task EditCommandAsync(AtomicCommandItem cmd)
    {
        if (_client is null) return;
        var dlg = new AtomicCommandDialog(cmd) { Owner = Window.GetWindow(this) };
        if (dlg.ShowDialog() != true) return;

        try
        {
            await _client.CallRawAsync("cmd.update", new Dictionary<string, object?>
            {
                ["query"] = cmd.Id,
                ["name"] = dlg.CommandName,
                ["command_template"] = dlg.CommandTemplate,
                ["description"] = dlg.CommandDescription,
                ["risk_level"] = dlg.RiskLevel
            });
            ToastRequested?.Invoke($"已更新原子指令「{dlg.CommandName}」");
            await RefreshAsync();
        }
        catch (Exception ex) { ToastRequested?.Invoke($"更新指令失败: {ex.Message}"); }
    }

    private async Task EditPlaybookAsync(PlaybookItem pb)
    {
        if (_client is null) return;
        var owner = Window.GetWindow(this);
        var nameDlg = new TextPromptDialog("编辑组合流程", "流程名称:", pb.Name) { Owner = owner };
        if (nameDlg.ShowDialog() != true || string.IsNullOrWhiteSpace(nameDlg.Value)) return;
        string currentSteps = string.Join(", ", pb.Steps.Select(s => _commands.FirstOrDefault(c => c.Id == s.CommandId)?.Name ?? s.CommandId));
        string available = string.Join(", ", _commands.Select(c => c.Name));
        var stepsDlg = new TextPromptDialog("编辑步骤编排", $"按执行顺序填写原子指令名（逗号分隔，可选：{available}）:", currentSteps) { Owner = owner };
        if (stepsDlg.ShowDialog() != true || string.IsNullOrWhiteSpace(stepsDlg.Value)) return;
        var descDlg = new TextPromptDialog("编辑流程说明", "简短描述此组合流程的用途:", pb.Description) { Owner = owner };
        if (descDlg.ShowDialog() != true) return;

        var stepNames = stepsDlg.Value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var steps = new List<string>();
        foreach (string sn in stepNames)
        {
            var matched = _commands.FirstOrDefault(c => c.Name.Equals(sn, StringComparison.OrdinalIgnoreCase) || c.Id == sn);
            if (matched is not null)
                steps.Add(matched.Id);
        }
        if (steps.Count == 0)
        {
            ToastRequested?.Invoke("未匹配到有效的原子指令名称");
            return;
        }

        try
        {
            await _client.CallRawAsync("cmd.playbook_update",
                BuildPlaybookPayload(nameDlg.Value.Trim(), descDlg.Value.Trim(), steps, pb.Id));
            ToastRequested?.Invoke($"已更新组合流程「{nameDlg.Value.Trim()}」");
            await RefreshAsync();
        }
        catch (Exception ex) { ToastRequested?.Invoke($"更新流程失败: {ex.Message}"); }
    }

    private async Task RemoveCommandAsync(AtomicCommandItem cmd)
    {
        if (_client is null) return;
        try
        {
            await _client.CallRawAsync("cmd.remove", new Dictionary<string, object?> { ["query"] = cmd.Name });
            await RefreshAsync();
        }
        catch (Exception ex) { ToastRequested?.Invoke($"删除失败: {ex.Message}"); }
    }

    private async Task RemovePlaybookAsync(PlaybookItem pb)
    {
        if (_client is null) return;
        try
        {
            await _client.CallRawAsync("cmd.playbook_remove", new Dictionary<string, object?> { ["query"] = pb.Name });
            ToastRequested?.Invoke($"已删除流程「{pb.Name}」");
            await RefreshAsync();
        }
        catch (Exception ex) { ToastRequested?.Invoke($"删除流程失败: {ex.Message}"); }
    }

    private async Task RemovePolicyAsync(PolicyRuleItem r)
    {
        if (_client is null) return;
        try
        {
            await _client.CallRawAsync("cmd.policy_remove", new Dictionary<string, object?> { ["id"] = r.Id });
            ToastRequested?.Invoke("已删除策略规则");
            await RefreshAsync();
        }
        catch (Exception ex) { ToastRequested?.Invoke($"删除规则失败: {ex.Message}"); }
    }

    private void OnPrimaryActionClick(object sender, RoutedEventArgs e)
    {
        if (_activeTab == "playbooks") OnAddPlaybookClick();
        else if (_activeTab == "policies") OnAddPolicyClick();
        else OnAddCommandClick();
    }

    private async void OnAddCommandClick()
    {
        if (_client is null) return;
        var dlg = new AtomicCommandDialog { Owner = Window.GetWindow(this) };
        if (dlg.ShowDialog() != true) return;

        try
        {
            await _client.CallRawAsync("cmd.add", new Dictionary<string, object?>
            {
                ["name"] = dlg.CommandName,
                ["command_template"] = dlg.CommandTemplate,
                ["description"] = dlg.CommandDescription,
                ["risk_level"] = dlg.RiskLevel
            });
            ToastRequested?.Invoke($"已保存原子指令「{dlg.CommandName}」");
            await RefreshAsync();
        }
        catch (Exception ex) { ToastRequested?.Invoke($"新建指令失败: {ex.Message}"); }
    }

    private async void OnAddPlaybookClick()
    {
        if (_client is null) return;
        if (_commands.Count == 0)
        {
            ToastRequested?.Invoke("请先至少创建一条原子指令后再组合流程");
            return;
        }
        var nameDlg = new TextPromptDialog("新建组合流程", "流程名称（如 daily-healthcheck）:");
        if (nameDlg.ShowDialog() != true || string.IsNullOrWhiteSpace(nameDlg.Value)) return;
        string available = string.Join(", ", _commands.Select(c => c.Name));
        var stepsDlg = new TextPromptDialog("步骤编排", $"按执行顺序填写原子指令名（逗号分隔，可选：{available}）:", _commands[0].Name);
        if (stepsDlg.ShowDialog() != true || string.IsNullOrWhiteSpace(stepsDlg.Value)) return;
        var descDlg = new TextPromptDialog("流程说明", "简短描述此组合流程的用途:", "一键例行巡检");
        if (descDlg.ShowDialog() != true) return;

        var stepNames = stepsDlg.Value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var steps = new List<string>();
        foreach (string sn in stepNames)
        {
            var matched = _commands.FirstOrDefault(c => c.Name.Equals(sn, StringComparison.OrdinalIgnoreCase) || c.Id == sn);
            if (matched is not null)
                steps.Add(matched.Id);
        }
        if (steps.Count == 0)
        {
            ToastRequested?.Invoke("未匹配到有效的原子指令名称");
            return;
        }

        try
        {
            await _client.CallRawAsync("cmd.playbook_add",
                BuildPlaybookPayload(nameDlg.Value.Trim(), descDlg.Value.Trim(), steps));
            ToastRequested?.Invoke($"已创建组合流程「{nameDlg.Value.Trim()}」");
            await RefreshAsync();
        }
        catch (Exception ex) { ToastRequested?.Invoke($"创建流程失败: {ex.Message}"); }
    }

    private async void OnAddPolicyClick()
    {
        if (_client is null) return;
        var patDlg = new TextPromptDialog("新建安全策略规则", "要匹配的命令前缀或关键字（如 ros2 topic pub）:");
        if (patDlg.ShowDialog() != true || string.IsNullOrWhiteSpace(patDlg.Value)) return;
        var reasonDlg = new TextPromptDialog("拦截说明", "需要人工确认的原因:", "生产/硬件安全保护");
        if (reasonDlg.ShowDialog() != true) return;
        await SavePolicyRuleAsync(patDlg.Value.Trim(), "high_risk", reasonDlg.Value.Trim(), PolicyScopeModel.Global(), PolicyEffectHelper.Ask);
    }

    private async void OnQuickAddPolicyClick(object sender, RoutedEventArgs e)
    {
        string pat = PolicyPatternBox.Text.Trim();
        if (string.IsNullOrEmpty(pat))
        {
            ToastRequested?.Invoke("请输入命令前缀或匹配关键字");
            return;
        }

        string scopeType = (PolicyScopeCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "global";
        PolicyScopeModel scope;
        switch (scopeType)
        {
            case "tier":
                string tier = (PolicyScopeTierCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? HostTierHelper.Prod;
                scope = PolicyScopeModel.ForTier(tier);
                break;
            case "group":
                string grp = PolicyScopeValueBox.Text.Trim();
                if (string.IsNullOrEmpty(grp))
                {
                    ToastRequested?.Invoke("请输入目标分组名称");
                    return;
                }
                scope = PolicyScopeModel.ForGroup(grp);
                break;
            case "tag":
                string tag = PolicyScopeValueBox.Text.Trim().TrimStart('#').Trim();
                if (string.IsNullOrEmpty(tag))
                {
                    ToastRequested?.Invoke("请输入目标标签名称");
                    return;
                }
                scope = PolicyScopeModel.ForTag(tag);
                break;
            case "host":
                string hostVal = (PolicyScopeHostCombo.Text ?? "").Trim();
                if (string.IsNullOrEmpty(hostVal))
                {
                    ToastRequested?.Invoke("请选择或输入目标主机名称");
                    return;
                }
                scope = PolicyScopeModel.ForHost(hostVal);
                break;
            default:
                scope = PolicyScopeModel.Global();
                break;
        }

        string risk = (PolicyRiskCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "high_risk";
        string effect = (PolicyEffectCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? PolicyEffectHelper.Ask;
        string reason = PolicyReasonBox.Text.Trim();

        await SavePolicyRuleAsync(pat, risk, reason, scope, effect);
        PolicyPatternBox.Clear();
        PolicyReasonBox.Clear();
        if (scopeType is "group" or "tag")
            PolicyScopeValueBox.Clear();
    }

    private async Task SavePolicyRuleAsync(
        string pattern,
        string riskLevel,
        string reason,
        PolicyScopeModel? scope = null,
        string? effect = null)
    {
        if (_client is null) return;
        try
        {
            var effectiveScope = scope ?? PolicyScopeModel.Global();
            string effectiveEffect = PolicyEffectHelper.Normalize(effect);
            await _client.CallRawAsync("cmd.policy_add", new Dictionary<string, object?>
            {
                ["pattern"] = pattern,
                ["risk_level"] = riskLevel,
                ["reason"] = reason,
                ["scope"] = effectiveScope.ToRpcDictionary(),
                ["effect"] = effectiveEffect
            });
            ToastRequested?.Invoke($"已添加策略规则「{pattern}」（{effectiveScope.DisplayLabel} · {PolicyEffectHelper.DisplayName(effectiveEffect)}）");
            await RefreshAsync();
        }
        catch (Exception ex) { ToastRequested?.Invoke($"添加规则失败: {ex.Message}"); }
    }

    private void OnHideOutputClick(object sender, RoutedEventArgs e) => OutputCard.Visibility = Visibility.Collapsed;
    private async void OnRefreshClick(object sender, RoutedEventArgs e) => await RefreshAsync();
}
