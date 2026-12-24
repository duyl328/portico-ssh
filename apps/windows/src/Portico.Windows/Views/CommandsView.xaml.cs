using System.Windows;
using System.Windows.Controls;
using Portico.Windows.Controls;
using Portico.Windows.Models;
using Portico.Windows.Services;
using Wpf.Ui.Controls;
using TextBlock = System.Windows.Controls.TextBlock;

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
        => SuggestionsBanner.SetSuggestions(suggestions);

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

    public static Dictionary<string, object?> BuildAtomicRunPayload(
        string hostId,
        string commandName,
        Dictionary<string, string> paramMap) =>
        new()
        {
            ["host"] = hostId,
            ["command"] = commandName,
            ["params"] = paramMap
        };

    public static Dictionary<string, object?> BuildPlaybookPayload(
        string name,
        string description,
        List<string> stepRefs,
        string? queryId = null)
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

    private void RenderCommands(List<AtomicCommandItem> cmds)
    {
        TabCommands.Content = $"原子指令 ({cmds.Count})";
        CommandsAtomicRenderer.RenderCommands(
            CommandsPanel,
            cmds,
            new AtomicCommandCallbacks(RunAtomicAsync, EditCommandAsync, RemoveCommandAsync, CopyTextWithToast));
    }

    private void RenderPlaybooks(List<PlaybookItem> playbooks)
    {
        TabPlaybooks.Content = $"组合流程 ({playbooks.Count})";
        CommandsPlaybookPolicyRenderer.RenderPlaybooks(
            PlaybooksPanel,
            playbooks,
            _commands,
            new PlaybookCallbacks(RunPlaybookAsync, EditPlaybookAsync, RemovePlaybookAsync, CopyTextWithToast));
    }

    private void RenderPolicies(List<PolicyRuleItem> rules)
    {
        TabPolicies.Content = $"安全策略 ({rules.Count})";
        CommandsPlaybookPolicyRenderer.RenderPolicies(
            PoliciesPanel,
            rules,
            new PolicyRuleCallbacks(RemovePolicyAsync, CopyTextWithToast));
    }

    private ExecutionOutputTargets CreateOutputTargets() => new(
        Dispatcher,
        OutputCard,
        LegacyOutputBorder,
        BatchResultsScroll,
        BatchResultsPanel,
        TxtOutputTitle,
        RunOutputBox,
        msg => ToastRequested?.Invoke(msg));

    private Task RunAtomicAsync(AtomicCommandItem cmd) =>
        CommandsExecutionCoordinator.RunAtomicAsync(_client, ResolveTargetHosts(), cmd, CreateOutputTargets());

    private Task RunPlaybookAsync(PlaybookItem pb) =>
        CommandsExecutionCoordinator.RunPlaybookAsync(_client, ResolveTargetHosts(), _commands, pb, CreateOutputTargets());

    private void CopyTextWithToast(string text, string toast)
    {
        try
        {
            Clipboard.SetText(text);
            ToastRequested?.Invoke(toast);
        }
        catch { }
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
            BatchHostsWrap.Children.Add(FleetUiPrimitives.CreateCaptionText("暂无可用主机", muted: true));
            UpdateBatchSummaryUi();
            return;
        }

        foreach (var host in _hosts)
        {
            var content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center
            };
            var nameLbl = FleetUiPrimitives.CreateCaptionText(host.Name, tabular: true);
            nameLbl.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorPrimaryBrush");
            nameLbl.Margin = new Thickness(0, 0, 6, 0);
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

        if (BatchSummaryPill is not null)
        {
            BatchSummaryPill.SetResourceReference(
                Border.BackgroundProperty,
                count > 0 ? "AccentSubtleBgBrush" : "QuietTierBgBrush");
            TxtBatchSummary.SetResourceReference(
                TextBlock.ForegroundProperty,
                count > 0 ? "AccentFillColorDefaultBrush" : "TextFillColorSecondaryBrush");
        }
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

    private void OnHideOutputClick(object sender, RoutedEventArgs e) => OutputCard.Visibility = Visibility.Collapsed;
    private async void OnRefreshClick(object sender, RoutedEventArgs e) => await RefreshAsync();
}
