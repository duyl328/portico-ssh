using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Shapes;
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
    private string _activeTab = "commands";

    public event Action<string>? ToastRequested;

    public CommandsView()
    {
        InitializeComponent();
        UpdateTabUi();
    }

    public void Attach(DaemonClient client) => _client = client;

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
    }

    private void SyncHostPickerSelection()
    {
        if (_host is not null && _hosts.Count > 0)
        {
            var match = _hosts.FirstOrDefault(h => h.Id == _host.Id);
            if (match is not null) HostPicker.SelectedItem = match;
        }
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

    public async Task RefreshAsync()
    {
        if (_client is null) return;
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
                Appearance = ControlAppearance.Danger,
                Padding = new Thickness(9, 4, 9, 4),
                FontSize = 11.5
            };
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
                Appearance = ControlAppearance.Danger,
                Padding = new Thickness(9, 4, 9, 4),
                FontSize = 11.5
            };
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
            PoliciesPanel.Children.Add(BuildEmptyCard("暂无自定义策略规则（内置 L1/L2/L3 风险分析器已启用）。可在上方快捷栏添加需强制拦截或放行的命令模式。"));
            return;
        }

        foreach (var r in rules)
        {
            var card = CreateItemCard();
            var dock = new DockPanel();

            var btnDel = new Wpf.Ui.Controls.Button
            {
                Content = "删除",
                Appearance = ControlAppearance.Danger,
                Padding = new Thickness(9, 4, 9, 4),
                FontSize = 11.5,
                VerticalAlignment = VerticalAlignment.Center
            };
            btnDel.Click += async (_, _) => await RemovePolicyAsync(r);
            DockPanel.SetDock(btnDel, Dock.Right);
            dock.Children.Add(btnDel);

            var sp = new StackPanel { Margin = new Thickness(0, 0, 14, 0) };
            var top = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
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
            top.Children.Add(BuildRiskPill(r.RiskLevel));
            sp.Children.Add(top);

            if (!string.IsNullOrWhiteSpace(r.Reason))
            {
                var reasonBlock = new System.Windows.Controls.TextBlock
                {
                    Text = r.Reason,
                    FontSize = 12,
                    Margin = new Thickness(0, 4, 0, 0)
                };
                reasonBlock.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextSecondaryBrush");
                sp.Children.Add(reasonBlock);
            }

            dock.Children.Add(sp);
            card.Content = dock;
            PoliciesPanel.Children.Add(card);
        }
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
            Margin = new Thickness(8, 0, 0, 0),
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

        BtnPrimaryAction.Content = _activeTab switch
        {
            "playbooks" => "新建流程",
            "policies" => "弹窗新建",
            _ => "新建指令"
        };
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

    private async Task RunAtomicAsync(AtomicCommandItem cmd)
    {
        if (_client is null || _host is null)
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
        try
        {
            JsonNode? res = await _client.CallRawAsync("ai.run_atomic",
                BuildAtomicRunPayload(_host.Id, cmd.Name, paramMap),
                TimeSpan.FromSeconds(45));
            string status = res?["status"]?.GetValue<string>() ?? "ok";
            TxtOutputTitle.Text = $"执行输出 · {cmd.Name} @ {_host.Name} · {DisplayFormatters.FormatAiStatusLabel(status)}";
            var lines = res?["lines"]?.AsArray()?.Select(x => DisplayFormatters.StripAnsi(x?.GetValue<string>() ?? "")) ?? Array.Empty<string>();
            string body = string.Join("\r\n", lines);
            if (string.IsNullOrWhiteSpace(body) && status is "pending_approval" or "handed_over" or "rejected")
                body = $"[{DisplayFormatters.FormatAiStatusLabel(status)}] {res?["error"]?.GetValue<string>() ?? "已转入安全审批/终端处理流程"}";
            RunOutputBox.Text = body;
            OutputCard.Visibility = Visibility.Visible;
            ToastRequested?.Invoke($"已在 {_host.Name} 执行「{cmd.Name}」（{DisplayFormatters.FormatAiStatusLabel(status)}）");
        }
        catch (Exception ex) { ToastRequested?.Invoke($"执行失败: {ex.Message}"); }
    }

    private async Task RunPlaybookAsync(PlaybookItem pb)
    {
        if (_client is null || _host is null)
        {
            ToastRequested?.Invoke("请先在右上角选择要执行的主机");
            return;
        }
        if (pb.Steps.Count == 0)
        {
            ToastRequested?.Invoke("该组合流程暂无步骤");
            return;
        }
        var sb = new System.Text.StringBuilder();
        TxtOutputTitle.Text = $"组合流程 · {pb.Name} @ {_host.Name}";
        OutputCard.Visibility = Visibility.Visible;
        try
        {
            for (int i = 0; i < pb.Steps.Count; i++)
            {
                var step = pb.Steps[i];
                var cmd = _commands.FirstOrDefault(c => c.Id == step.CommandId || c.Name == step.CommandId);
                string cmdRef = cmd?.Name ?? step.CommandId;
                sb.AppendLine($"=== [{i + 1}/{pb.Steps.Count}] {cmdRef} ===");
                JsonNode? res = await _client.CallRawAsync("ai.run_atomic",
                    BuildAtomicRunPayload(_host.Id, cmdRef, new Dictionary<string, string>()),
                    TimeSpan.FromSeconds(45));
                var lines = res?["lines"]?.AsArray()?.Select(x => DisplayFormatters.StripAnsi(x?.GetValue<string>() ?? "")) ?? Array.Empty<string>();
                foreach (var l in lines) sb.AppendLine(l);
                string status = res?["status"]?.GetValue<string>() ?? "ok";
                int? rc = res?["exit_code"]?.GetValue<int?>();
                if (!status.Equals("ok", StringComparison.OrdinalIgnoreCase) || (rc is not null && rc != 0))
                {
                    sb.AppendLine($"[{DisplayFormatters.FormatAiStatusLabel(status)}{(rc is not null ? $" | exit {rc}" : "")}]");
                    if (step.StopOnError)
                    {
                        sb.AppendLine("已按 stop_on_error 停止后续步骤。");
                        break;
                    }
                }
                sb.AppendLine();
            }
            RunOutputBox.Text = sb.ToString().TrimEnd();
            ToastRequested?.Invoke($"组合流程「{pb.Name}」执行完成");
        }
        catch (Exception ex)
        {
            sb.AppendLine($"[执行中断] {ex.Message}");
            RunOutputBox.Text = sb.ToString().TrimEnd();
            ToastRequested?.Invoke($"组合流程执行失败: {ex.Message}");
        }
    }

    private async Task EditCommandAsync(AtomicCommandItem cmd)
    {
        if (_client is null) return;
        var owner = Window.GetWindow(this);
        var nameDlg = new TextPromptDialog("编辑原子指令", "指令名称:", cmd.Name) { Owner = owner };
        if (nameDlg.ShowDialog() != true || string.IsNullOrWhiteSpace(nameDlg.Value)) return;
        var tplDlg = new TextPromptDialog("编辑命令模板", "Shell 命令模板（参数可用 {{param}}）:", cmd.CommandTemplate) { Owner = owner };
        if (tplDlg.ShowDialog() != true || string.IsNullOrWhiteSpace(tplDlg.Value)) return;
        var descDlg = new TextPromptDialog("编辑用途说明", "供人与 AI 阅读的简短说明:", cmd.Description) { Owner = owner };
        if (descDlg.ShowDialog() != true) return;
        var riskDlg = new TextPromptDialog("风险等级", "请输入 read_only、controlled 或 high_risk:", cmd.RiskLevel) { Owner = owner };
        if (riskDlg.ShowDialog() != true) return;
        string risk = riskDlg.Value.Trim().ToLowerInvariant() is "read_only" or "controlled" or "high_risk"
            ? riskDlg.Value.Trim().ToLowerInvariant()
            : cmd.RiskLevel;

        try
        {
            await _client.CallRawAsync("cmd.update", new Dictionary<string, object?>
            {
                ["query"] = cmd.Id,
                ["name"] = nameDlg.Value.Trim(),
                ["command_template"] = tplDlg.Value.Trim(),
                ["description"] = descDlg.Value.Trim(),
                ["risk_level"] = risk
            });
            ToastRequested?.Invoke($"已更新原子指令「{nameDlg.Value.Trim()}」");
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
        var nameDlg = new TextPromptDialog("新建原子指令", "指令名称（如 gpu-check）:");
        if (nameDlg.ShowDialog() != true || string.IsNullOrWhiteSpace(nameDlg.Value)) return;
        var tplDlg = new TextPromptDialog("命令模板", "Shell 命令模板（参数可用 {{param}}）:", "nvidia-smi --query-gpu=name,utilization.gpu,temperature.gpu --format=csv");
        if (tplDlg.ShowDialog() != true || string.IsNullOrWhiteSpace(tplDlg.Value)) return;
        var descDlg = new TextPromptDialog("用途说明", "供人与 AI 阅读的简短说明:", "查看 GPU 利用率与温度");
        if (descDlg.ShowDialog() != true) return;

        try
        {
            await _client.CallRawAsync("cmd.add", new Dictionary<string, object?>
            {
                ["name"] = nameDlg.Value.Trim(),
                ["command_template"] = tplDlg.Value.Trim(),
                ["description"] = descDlg.Value.Trim(),
                ["risk_level"] = "read_only"
            });
            ToastRequested?.Invoke($"已保存原子指令「{nameDlg.Value.Trim()}」");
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
        await SavePolicyRuleAsync(patDlg.Value.Trim(), "high_risk", reasonDlg.Value.Trim());
    }

    private async void OnQuickAddPolicyClick(object sender, RoutedEventArgs e)
    {
        string pat = PolicyPatternBox.Text.Trim();
        if (string.IsNullOrEmpty(pat))
        {
            ToastRequested?.Invoke("请输入命令前缀或匹配关键字");
            return;
        }
        string risk = (PolicyRiskCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "high_risk";
        string reason = PolicyReasonBox.Text.Trim();
        await SavePolicyRuleAsync(pat, risk, reason);
        PolicyPatternBox.Clear();
        PolicyReasonBox.Clear();
    }

    private async Task SavePolicyRuleAsync(string pattern, string riskLevel, string reason)
    {
        if (_client is null) return;
        try
        {
            await _client.CallRawAsync("cmd.policy_add", new Dictionary<string, object?>
            {
                ["pattern"] = pattern,
                ["risk_level"] = riskLevel,
                ["reason"] = reason
            });
            ToastRequested?.Invoke($"已添加策略规则「{pattern}」");
            await RefreshAsync();
        }
        catch (Exception ex) { ToastRequested?.Invoke($"添加规则失败: {ex.Message}"); }
    }

    private void OnHideOutputClick(object sender, RoutedEventArgs e) => OutputCard.Visibility = Visibility.Collapsed;
    private async void OnRefreshClick(object sender, RoutedEventArgs e) => await RefreshAsync();
}
