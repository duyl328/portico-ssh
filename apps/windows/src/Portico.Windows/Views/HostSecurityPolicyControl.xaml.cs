using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Shapes;
using Portico.Windows.Controls;
using Portico.Windows.Models;
using Portico.Windows.Services;
using ControlAppearance = Wpf.Ui.Controls.ControlAppearance;
using SymbolIcon = Wpf.Ui.Controls.SymbolIcon;
using SymbolRegular = Wpf.Ui.Controls.SymbolRegular;
using UiButton = Wpf.Ui.Controls.Button;
using UiTextBox = Wpf.Ui.Controls.TextBox;

namespace Portico.Windows.Views;

public partial class HostSecurityPolicyControl : UserControl
{
    private sealed class BastionStepDraft { public string Expect = "", Send = "", TimeoutText = "10000"; public bool SendNewline = true; }

    private SecurityPolicyService? _policyService;
    private HostItem? _host;
    private string? _loadedHostId, _sudoStatusHostId;
    private List<PolicyRuleItem> _allRules = new();
    private SudoCredentialStatusModel? _sudoStatus;
    private bool _sudoStatusLoading, _advancedExpanded, _suppressEvents, _isBusy, _pathsDirty, _bastionDirty;
    private string _activeTab = "rules";
    private readonly List<BastionStepDraft> _bastionSteps = new();

    public event Action<HostItem>? HostUpdated;
    public event Action? PolicyRulesChanged;
    public event Action<string>? StatusMessage;

    public HostSecurityPolicyControl()
    {
        InitializeComponent();
        string uid = Guid.NewGuid().ToString("N");
        foreach (var r in TierRadios()) r.GroupName = $"Tier_{uid}";
        foreach (var r in new[] { TabRules, TabPaths, TabSudo, TabBastion }) r.GroupName = $"Tab_{uid}";
        RadTransportExec.GroupName = RadTransportBastion.GroupName = $"Transport_{uid}";
        foreach (var (rad, tier) in new[] { (RadTierDev, HostTierHelper.Dev), (RadTierStaging, HostTierHelper.Staging), (RadTierProd, HostTierHelper.Prod), (RadTierHardware, HostTierHelper.Hardware), (RadTierReadOnly, HostTierHelper.ReadOnly) })
            rad.ToolTip = HostTierHelper.PresetSubtitle(tier);
    }

    public void Initialize(SecurityPolicyService policyService) => _policyService = policyService;

    public void SetHost(HostItem host, IReadOnlyList<PolicyRuleItem>? allRules = null)
    {
        bool switched = !string.Equals(_loadedHostId, host.Id, StringComparison.OrdinalIgnoreCase);
        _host = host;
        _loadedHostId = host.Id;
        if (allRules is not null) _allRules = allRules.ToList();

        if (switched)
        {
            _pathsDirty = _bastionDirty = _sudoStatusLoading = false;
            _sudoStatus = null; _sudoStatusHostId = null;
            SudoPasswordBox.Clear(); TxtRulePattern.Text = ""; ClearError();
        }
        if (switched || !_pathsDirty) LoadPathsEditor(host);
        if (switched || !_bastionDirty) LoadBastionEditor(host);
        RenderHeaderAndMatrix(host); RenderRulesList(); RenderSudoState(); UpdateAdvancedToggleLabel();

        if (_policyService is null) return;
        if (allRules is null && (switched || _allRules.Count == 0)) _ = RefreshPolicyRulesAsync(host.Id);
        if ((_advancedExpanded || _activeTab == "sudo") && NeedSudoStatusRefresh(host.Id)) _ = RefreshSudoStatusAsync(host.Id);
    }

    private RadioButton[] TierRadios() => [RadTierDev, RadTierStaging, RadTierProd, RadTierHardware, RadTierReadOnly];
    private bool NeedSudoStatusRefresh(string hostId) => !_sudoStatusLoading && !string.Equals(_sudoStatusHostId, hostId, StringComparison.OrdinalIgnoreCase);

    // --- Header, 5-Tier Presets & 3-Column Live Matrix ---

    private void RenderHeaderAndMatrix(HostItem host)
    {
        string tier = host.EffectiveTier;
        var pol = host.EffectiveSecurityPolicy;
        TierBadgeHost.Content = HostTierBadgeFactory.Create(tier, compact: false);

        HeaderFlagsPanel.Children.Clear();
        if (pol.TouchIdSudoEnabled && tier != HostTierHelper.ReadOnly)
            HeaderFlagsPanel.Children.Add(MakePill("受控 sudo", "BadgeWarnBgBrush", "BadgeWarnFgBrush"));
        if (host.EffectiveTransportMode.IsBastionShell)
            HeaderFlagsPanel.Children.Add(MakePill("堡垒机", "LatencyPillBgBrush", "GpuAccentBrush"));

        WithSuppressedEvents(() => { foreach (var r in TierRadios()) r.IsChecked = string.Equals(r.Tag as string, tier, StringComparison.OrdinalIgnoreCase); });

        var (l1, l2, l3) = HostTierHelper.PermissionMatrix(tier, pol.CountdownSecs);
        ApplyPermissionPill(PillL1, TxtL1, l1); ApplyPermissionPill(PillL2, TxtL2, l2); ApplyPermissionPill(PillL3, TxtL3, l3);
    }

    private static void ApplyPermissionPill(Border pill, TextBlock label, string text)
    {
        label.Text = text;
        (string bg, string fg) = text switch
        {
            "自动放行" or "允许范围内自动" => ("BadgeSuccessBgBrush", "BadgeSuccessFgBrush"),
            "弹窗审批" => ("BadgeWarnBgBrush", "BadgeWarnFgBrush"),
            "强制移交终端" => ("HandoverSoftBrush", "HandoverBrush"),
            "拒绝写入" or "拒绝高危" => ("BadgeDangerBgBrush", "BadgeDangerFgBrush"),
            _ when text.StartsWith("倒计时", StringComparison.Ordinal) => ("LatencyPillBgBrush", "GpuAccentBrush"),
            _ => ("LatencyPillBgBrush", "LatencyPillFgBrush")
        };
        pill.SetResourceReference(Border.BackgroundProperty, bg);
        label.SetResourceReference(TextBlock.ForegroundProperty, fg);
    }

    private void UpdateAdvancedToggleLabel()
    {
        int ruleCount = GetMatchingHostRules().Count;
        int total = ruleCount;
        if (_host is not null)
        {
            var pol = _host.EffectiveSecurityPolicy;
            total += pol.AllowedWritePaths.Count + pol.DenyPaths.Count;
            if (pol.TouchIdSudoEnabled && _host.EffectiveTier != HostTierHelper.ReadOnly) total++;
            if (_host.EffectiveTransportMode.IsBastionShell) total++;
        }
        TxtAdvancedToggle.Text = total > 0 ? $"高级策略配置 ({total})" : "高级策略配置";
        IconAdvancedChevron.Symbol = _advancedExpanded ? SymbolRegular.ChevronUp20 : SymbolRegular.ChevronDown20;
        TabRules.Content = ruleCount > 0 ? $"已记住规则 ({ruleCount})" : "已记住规则";
    }

    private async void OnTierRadioClick(object sender, RoutedEventArgs e)
    {
        if (_suppressEvents || _isBusy || _host is null || _policyService is null || sender is not RadioButton { Tag: string rawTier }) return;
        string tier = HostTierHelper.Normalize(rawTier);
        if (string.Equals(_host.EffectiveTier, tier, StringComparison.OrdinalIgnoreCase)) return;

        await RunBusyAsync("保存策略中…", "切换安全级别失败", async () =>
        {
            var updated = await _policyService.SetHostSecurityPolicyAsync(_host.Id, tier: tier);
            ApplyUpdatedHost(updated, $"已切换为「{HostTierHelper.DisplayName(updated.EffectiveTier)}」");
        }, onError: () => { if (_host is not null) RenderHeaderAndMatrix(_host); });
    }

    private void OnToggleAdvancedClick(object sender, RoutedEventArgs e)
    {
        _advancedExpanded = !_advancedExpanded;
        AdvancedDrawer.Visibility = _advancedExpanded ? Visibility.Visible : Visibility.Collapsed;
        UpdateAdvancedToggleLabel();
        if (_advancedExpanded && _host is not null && _policyService is not null && NeedSudoStatusRefresh(_host.Id))
            _ = RefreshSudoStatusAsync(_host.Id);
    }

    private void OnAdvancedTabClick(object sender, RoutedEventArgs e)
    {
        if (sender is not RadioButton { Tag: string tab }) return;
        _activeTab = tab;
        RulesPanel.Visibility = tab == "rules" ? Visibility.Visible : Visibility.Collapsed;
        PathsPanel.Visibility = tab == "paths" ? Visibility.Visible : Visibility.Collapsed;
        SudoPanel.Visibility = tab == "sudo" ? Visibility.Visible : Visibility.Collapsed;
        BastionPanel.Visibility = tab == "bastion" ? Visibility.Visible : Visibility.Collapsed;
        ClearError();
        if (tab == "sudo" && _host is not null && _policyService is not null && NeedSudoStatusRefresh(_host.Id))
            _ = RefreshSudoStatusAsync(_host.Id);
    }

    // --- Tab A: Learned / Scoped Rules ---

    private List<PolicyRuleItem> GetMatchingHostRules() => _host is null
        ? new List<PolicyRuleItem>()
        : _allRules.Where(r => r.EffectiveScope.MatchesHost(_host))
            .OrderByDescending(r => r.EffectiveScope.Specificity)
            .ThenBy(r => r.Pattern, StringComparer.OrdinalIgnoreCase).ToList();

    private void RenderRulesList()
    {
        RulesListPanel.Children.Clear();
        var matched = GetMatchingHostRules();
        if (matched.Count == 0)
        {
            var empty = new TextBlock { Text = "暂无匹配此主机的已记住规则。审批弹窗勾选放行后会自动记录在此，也可在下方手动添加。", FontSize = 11.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 2) };
            empty.SetResourceReference(TextBlock.ForegroundProperty, "TextTertiaryBrush");
            RulesListPanel.Children.Add(empty);
            return;
        }
        foreach (var rule in matched) RulesListPanel.Children.Add(BuildRuleRow(rule));
    }

    private Border BuildRuleRow(PolicyRuleItem rule)
    {
        string eff = string.IsNullOrWhiteSpace(rule.Effect)
            ? rule.RiskLevel switch { "high_risk" => PolicyEffectHelper.Deny, "read_only" => PolicyEffectHelper.Allow, _ => PolicyEffectHelper.Ask }
            : PolicyEffectHelper.Normalize(rule.Effect);
        (string bg, string fg) = eff switch
        {
            PolicyEffectHelper.Allow => ("BadgeSuccessBgBrush", "BadgeSuccessFgBrush"),
            PolicyEffectHelper.CountdownAuto => ("LatencyPillBgBrush", "GpuAccentBrush"),
            PolicyEffectHelper.HandoverOnly => ("HandoverSoftBrush", "HandoverBrush"),
            PolicyEffectHelper.Deny => ("BadgeDangerBgBrush", "BadgeDangerFgBrush"),
            _ => ("BadgeWarnBgBrush", "BadgeWarnFgBrush")
        };

        var dock = new DockPanel { LastChildFill = true };
        var delBtn = MakeIconButton(SymbolRegular.Delete20, "删除规则", "TextTertiaryBrush", 26, true, () => _ = DeletePolicyRuleAsync(rule));
        DockPanel.SetDock(delBtn, Dock.Right); dock.Children.Add(delBtn);

        var badges = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
        badges.Children.Add(MakePill(rule.EffectiveScope.DisplayLabel, "LatencyPillBgBrush", "LatencyPillFgBrush"));
        badges.Children.Add(MakePill(PolicyEffectHelper.DisplayName(eff), bg, fg));
        DockPanel.SetDock(badges, Dock.Left); dock.Children.Add(badges);

        var info = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var pat = new TextBlock { Text = rule.Pattern, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        pat.SetResourceReference(TextBlock.FontFamilyProperty, "MonoFont");
        pat.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
        info.Children.Add(pat);

        if (!string.IsNullOrWhiteSpace(rule.Reason))
        {
            var reason = new TextBlock { Text = $" · {rule.Reason.Trim()}", FontSize = 11, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
            reason.SetResourceReference(TextBlock.ForegroundProperty, "TextTertiaryBrush");
            info.Children.Add(reason);
        }
        dock.Children.Add(info);
        return MakeRowCard(dock, new Thickness(9, 6, 6, 6), 5);
    }

    private async Task RefreshPolicyRulesAsync(string expectedHostId)
    {
        if (_policyService is null) return;
        try
        {
            var rules = await _policyService.ListPolicyRulesAsync();
            if (!string.Equals(_host?.Id, expectedHostId, StringComparison.OrdinalIgnoreCase)) return;
            _allRules = rules;
            RenderRulesList();
            UpdateAdvancedToggleLabel();
        }
        catch { }
    }

    private void OnRulePatternKeyDown(object sender, KeyEventArgs e) { if (e.Key == Key.Enter) { e.Handled = true; _ = AddHostRuleAsync(); } }
    private void OnAddRuleClick(object sender, RoutedEventArgs e) => _ = AddHostRuleAsync();

    private async Task AddHostRuleAsync()
    {
        if (_isBusy || _host is null || _policyService is null) return;
        string pattern = TxtRulePattern.Text.Trim();
        if (string.IsNullOrWhiteSpace(pattern)) { ShowError("请输入要匹配的命令前缀或规则模式。"); return; }

        string effect = PolicyEffectHelper.Normalize((CmbRuleEffect.SelectedItem as ComboBoxItem)?.Tag as string ?? PolicyEffectHelper.Allow);
        string risk = effect is PolicyEffectHelper.Deny or PolicyEffectHelper.HandoverOnly ? "high_risk" : "controlled";

        await RunBusyAsync("添加规则中…", "添加主机规则失败", async () =>
        {
            var created = await _policyService.AddScopedPolicyRuleAsync(pattern, risk, null, PolicyScopeModel.ForHost(_host.Name), effect);
            _allRules.RemoveAll(r => string.Equals(r.Id, created.Id, StringComparison.OrdinalIgnoreCase));
            _allRules.Add(created);
            TxtRulePattern.Text = "";
            RenderRulesList();
            UpdateAdvancedToggleLabel();
            PolicyRulesChanged?.Invoke();
            StatusMessage?.Invoke($"已添加主机规则：{created.Pattern}");
        });
    }

    private async Task DeletePolicyRuleAsync(PolicyRuleItem rule)
    {
        if (_isBusy || _policyService is null) return;
        await RunBusyAsync("删除规则中…", "删除规则失败", async () =>
        {
            await _policyService.RemovePolicyRuleAsync(rule.Id);
            _allRules.RemoveAll(r => string.Equals(r.Id, rule.Id, StringComparison.OrdinalIgnoreCase));
            RenderRulesList();
            UpdateAdvancedToggleLabel();
            PolicyRulesChanged?.Invoke();
            StatusMessage?.Invoke($"已删除规则：{rule.Pattern}");
        });
    }

    // --- Tab B: Directory Boundaries & STG Countdown ---

    private void LoadPathsEditor(HostItem host) => WithSuppressedEvents(() =>
    {
        var pol = host.EffectiveSecurityPolicy;
        TxtAllowedPaths.Text = string.Join(Environment.NewLine, pol.AllowedWritePaths);
        TxtDenyPaths.Text = string.Join(Environment.NewLine, pol.DenyPaths);
        TxtCountdownSecs.Text = pol.CountdownSecs?.ToString() ?? "";
    });

    private void OnPathsInputChanged(object sender, TextChangedEventArgs e) { if (!_suppressEvents) _pathsDirty = true; }

    private async void OnSavePathsClick(object sender, RoutedEventArgs e)
    {
        if (_isBusy || _host is null || _policyService is null) return;
        ClearError();
        string raw = TxtCountdownSecs.Text.Trim();
        bool clearCountdown = string.IsNullOrWhiteSpace(raw);
        ulong? secs = null;
        if (!clearCountdown)
        {
            if (!ulong.TryParse(raw, out ulong parsed)) { ShowError("倒计时秒数必须是 1 到 60 之间的整数，或留空恢复默认。"); return; }
            if (HostSecurityValidator.ValidateCountdownSeconds(parsed) is string err) { ShowError(err); return; }
            secs = parsed;
        }

        await RunBusyAsync("保存目录策略中…", "保存目录边界与倒计时失败", async () =>
        {
            var updated = await _policyService.SetHostSecurityPolicyAsync(
                _host.Id, allowedWritePaths: ParsePathLines(TxtAllowedPaths.Text),
                denyPaths: ParsePathLines(TxtDenyPaths.Text), countdownSecs: secs, clearCountdownSecs: clearCountdown);
            _pathsDirty = false;
            ApplyUpdatedHost(updated, "已保存目录边界与倒计时配置");
        });
    }

    private static List<string> ParsePathLines(string raw) =>
        raw.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).Select(s => s.Trim()).Where(s => !string.IsNullOrEmpty(s)).Distinct(StringComparer.Ordinal).ToList();

    // --- Tab C: Controlled Sudo Credentials ---

    private void RenderSudoState()
    {
        if (_host is null) return;
        bool isRo = _host.EffectiveTier == HostTierHelper.ReadOnly;
        WithSuppressedEvents(() => { TglSudoEnabled.IsChecked = !isRo && _host.EffectiveSecurityPolicy.TouchIdSudoEnabled; TglSudoEnabled.IsEnabled = !isRo && !_isBusy; });
        TxtSudoHint.Text = isRo ? "只读 RO 模式下不可启用 sudo 凭据复用。" : "开启后人工审批通过可自动注入本机 Vault 加密保存的 sudo 密码，绝不向 AI 暴露明文。";

        (string dotKey, string textKey, string msg, bool hasPwd) = _sudoStatusLoading
            ? ("TextTertiaryBrush", "TextSecondaryBrush", "正在查询 Vault 凭据状态…", false)
            : _sudoStatus?.HasStoredPassword == true
                ? ("StatusOnlineBrush", "BadgeSuccessFgBrush", "本机 Vault 已加密保存此主机的 sudo 密码", true)
                : ("TextTertiaryBrush", "TextSecondaryBrush", "本机 Vault 尚未保存 sudo 密码", false);

        DotSudoStatus.SetResourceReference(Shape.FillProperty, dotKey);
        TxtSudoVaultStatus.SetResourceReference(TextBlock.ForegroundProperty, textKey);
        TxtSudoVaultStatus.Text = msg;
        BtnDeleteSudoPwd.Visibility = hasPwd ? Visibility.Visible : Visibility.Collapsed;
        SudoPasswordBox.IsEnabled = BtnSaveSudoPwd.IsEnabled = !isRo && !_isBusy;
        BtnDeleteSudoPwd.IsEnabled = !_isBusy;
    }

    private async Task RefreshSudoStatusAsync(string hostId)
    {
        if (_policyService is null) return;
        _sudoStatusLoading = true;
        RenderSudoState();
        try
        {
            var status = await _policyService.GetSudoCredentialStatusAsync(hostId);
            if (!string.Equals(_host?.Id, hostId, StringComparison.OrdinalIgnoreCase)) return;
            _sudoStatus = status;
            _sudoStatusHostId = hostId;
        }
        catch { if (string.Equals(_host?.Id, hostId, StringComparison.OrdinalIgnoreCase)) { _sudoStatus = null; _sudoStatusHostId = hostId; } }
        finally { _sudoStatusLoading = false; RenderSudoState(); }
    }

    private async void OnSudoToggleChanged(object sender, RoutedEventArgs e)
    {
        if (_suppressEvents || _isBusy || _host is null || _policyService is null) return;
        bool enabled = TglSudoEnabled.IsChecked == true;
        await RunBusyAsync("更新 sudo 策略中…", "更新 sudo 策略失败", async () =>
        {
            var updated = await _policyService.SetHostSecurityPolicyAsync(_host.Id, touchIdSudoEnabled: enabled);
            ApplyUpdatedHost(updated, enabled ? "已启用受控 sudo 凭据复用" : "已关闭受控 sudo 凭据复用");
        }, onError: RenderSudoState);
    }

    private void OnSudoPasswordKeyDown(object sender, KeyEventArgs e) { if (e.Key == Key.Enter) { e.Handled = true; _ = SaveSudoPasswordAsync(); } }
    private void OnSaveSudoPasswordClick(object sender, RoutedEventArgs e) => _ = SaveSudoPasswordAsync();

    private async Task SaveSudoPasswordAsync()
    {
        if (_isBusy || _host is null || _policyService is null) return;
        string secret = SudoPasswordBox.Password;
        SudoPasswordBox.Clear();
        if (string.IsNullOrEmpty(secret)) { ShowError("请先输入 sudo 密码再保存。"); return; }

        await RunBusyAsync("加密写入 Vault 中…", "保存 sudo 密码失败", async () =>
        {
            _sudoStatus = await _policyService.SetSudoCredentialAsync(_host.Id, secret);
            _sudoStatusHostId = _host.Id;
            RenderSudoState();
            StatusMessage?.Invoke("已将 sudo 密码加密存入本地 Vault");
        });
    }

    private async void OnDeleteSudoPasswordClick(object sender, RoutedEventArgs e)
    {
        if (_isBusy || _host is null || _policyService is null) return;
        await RunBusyAsync("删除 Vault 凭据中…", "删除已存 sudo 密码失败", async () =>
        {
            await _policyService.DeleteSudoCredentialAsync(_host.Id);
            if (_sudoStatus is not null) _sudoStatus.HasStoredPassword = false;
            RenderSudoState();
            StatusMessage?.Invoke("已删除本地 Vault 中保存的 sudo 密码");
        });
    }

    // --- Tab D: Bastion Interactive Shell Mode ---

    private void LoadBastionEditor(HostItem host)
    {
        var transport = host.EffectiveTransportMode;
        WithSuppressedEvents(() =>
        {
            RadTransportExec.IsChecked = !transport.IsBastionShell;
            RadTransportBastion.IsChecked = transport.IsBastionShell;
            TxtBastionReadyPrompt.Text = transport.ReadyPrompt ?? "";
        });
        _bastionSteps.Clear();
        if (transport.Steps is { Count: > 0 })
            foreach (var s in transport.Steps)
                _bastionSteps.Add(new BastionStepDraft { Expect = s.Expect, Send = s.Send, SendNewline = s.SendNewline, TimeoutText = s.TimeoutMs.ToString() });
        UpdateBastionModeVisibility();
        RenderBastionSteps();
        TxtTransportDirtyHint.Text = "";
    }

    private void UpdateBastionModeVisibility()
    {
        bool isBastion = RadTransportBastion.IsChecked == true;
        BastionConfigBody.Visibility = isBastion ? Visibility.Visible : Visibility.Collapsed;
        TxtBastionExecHint.Visibility = isBastion ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OnTransportModeClick(object sender, RoutedEventArgs e)
    {
        if (_suppressEvents) return;
        ClearError();
        if (RadTransportBastion.IsChecked == true && _bastionSteps.Count == 0)
            _bastionSteps.Add(new BastionStepDraft { Expect = "Select target:", Send = "1" });
        MarkBastionDirty();
        UpdateBastionModeVisibility();
        RenderBastionSteps();
    }

    private void OnBastionInputChanged(object sender, TextChangedEventArgs e) { if (!_suppressEvents) MarkBastionDirty(); }

    private void OnAddBastionStepClick(object sender, RoutedEventArgs e)
    {
        if (_bastionSteps.Count >= HostSecurityValidator.MaxBastionSteps) return;
        _bastionSteps.Add(new BastionStepDraft());
        MarkBastionDirty();
        RenderBastionSteps();
    }

    private void RenderBastionSteps()
    {
        BastionStepsPanel.Children.Clear();
        for (int i = 0; i < _bastionSteps.Count; i++) BastionStepsPanel.Children.Add(BuildBastionStepRow(i));
        TxtBastionStepCount.Text = $"{_bastionSteps.Count} / {HostSecurityValidator.MaxBastionSteps} 步";
        BtnAddBastionStep.IsEnabled = !_isBusy && _bastionSteps.Count < HostSecurityValidator.MaxBastionSteps;
    }

    private Border BuildBastionStepRow(int index)
    {
        var step = _bastionSteps[index];
        var grid = new Grid();
        foreach (var w in new GridLength[] { new(28), new(1.2, GridUnitType.Star), new(6), new(1.0, GridUnitType.Star), new(8), GridLength.Auto, new(8), new(76), new(6), GridLength.Auto })
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = w });

        var idxText = new TextBlock { Text = $"#{index + 1}", FontSize = 11, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        Typography.SetNumeralAlignment(idxText, FontNumeralAlignment.Tabular);
        idxText.SetResourceReference(TextBlock.ForegroundProperty, "TextTertiaryBrush");
        AddAt(grid, idxText, 0);
        AddAt(grid, MakeCompactTextBox(step.Expect, "Expect（匹配提示，如 Opt>）", true, v => { step.Expect = v; MarkBastionDirty(); }), 1);
        AddAt(grid, MakeCompactTextBox(step.Send, "Send（发送项，如 1）", true, v => { step.Send = v; MarkBastionDirty(); }), 3);

        var nlCheck = new CheckBox { Content = "换行", IsChecked = step.SendNewline, FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center };
        nlCheck.Checked += (_, _) => { step.SendNewline = true; MarkBastionDirty(); };
        nlCheck.Unchecked += (_, _) => { step.SendNewline = false; MarkBastionDirty(); };
        AddAt(grid, nlCheck, 5);

        var timeoutBox = MakeCompactTextBox(step.TimeoutText, "超时 ms", false, v => { step.TimeoutText = v; MarkBastionDirty(); }, "单步等待超时（500–120000 ms）");
        Typography.SetNumeralAlignment(timeoutBox, FontNumeralAlignment.Tabular);
        AddAt(grid, timeoutBox, 7);

        var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        actions.Children.Add(MakeIconButton(SymbolRegular.ArrowUp16, "上移", "TextSecondaryBrush", 24, index > 0, () => MoveBastionStep(index, index - 1)));
        actions.Children.Add(MakeIconButton(SymbolRegular.ArrowDown16, "下移", "TextSecondaryBrush", 24, index < _bastionSteps.Count - 1, () => MoveBastionStep(index, index + 1)));
        actions.Children.Add(MakeIconButton(SymbolRegular.Delete20, "删除步骤", "TextSecondaryBrush", 24, true, () => { _bastionSteps.RemoveAt(index); MarkBastionDirty(); RenderBastionSteps(); }));
        AddAt(grid, actions, 9);
        return MakeRowCard(grid, new Thickness(8, 6, 6, 6), 6);
    }

    private void MoveBastionStep(int from, int to)
    {
        if (from < 0 || to < 0 || from >= _bastionSteps.Count || to >= _bastionSteps.Count) return;
        (_bastionSteps[from], _bastionSteps[to]) = (_bastionSteps[to], _bastionSteps[from]);
        MarkBastionDirty();
        RenderBastionSteps();
    }

    private void MarkBastionDirty() { _bastionDirty = true; TxtTransportDirtyHint.Text = "有未保存的传输模式变更"; }

    private async void OnSaveTransportModeClick(object sender, RoutedEventArgs e)
    {
        if (_isBusy || _host is null || _policyService is null) return;
        ClearError();

        TransportModeModel mode;
        if (RadTransportBastion.IsChecked == true)
        {
            var models = new List<BastionStepModel>(_bastionSteps.Count);
            for (int i = 0; i < _bastionSteps.Count; i++)
            {
                var d = _bastionSteps[i];
                if (!ulong.TryParse(d.TimeoutText.Trim(), out ulong ms)) { ShowError($"第 {i + 1} 步超时时间必须是正整数（500–120000 ms）。"); return; }
                models.Add(new BastionStepModel { Expect = d.Expect.Trim(), Send = d.Send.Trim(), SendNewline = d.SendNewline, TimeoutMs = ms });
            }
            if (HostSecurityValidator.ValidateBastionSteps(models) is string err) { ShowError(err); return; }
            mode = TransportModeModel.BastionShell(models, TxtBastionReadyPrompt.Text);
        }
        else mode = TransportModeModel.Exec();

        await RunBusyAsync("保存传输模式中…", "保存传输模式失败", async () =>
        {
            var updated = await _policyService.UpdateHostTransportModeAsync(_host.Id, mode);
            _bastionDirty = false; TxtTransportDirtyHint.Text = "";
            LoadBastionEditor(updated);
            ApplyUpdatedHost(updated, mode.IsBastionShell ? "已保存堡垒机交互菜单传输模式" : "已切回标准 SSH Exec 传输模式");
        });
    }

    // --- Shared UI & State Helpers ---

    private async Task RunBusyAsync(string status, string errorPrefix, Func<Task> action, Action? onError = null)
    {
        ClearError();
        SetBusy(true, status);
        try { await action(); }
        catch (Exception ex) { ShowError($"{errorPrefix}：{ex.Message}"); onError?.Invoke(); }
        finally { SetBusy(false); }
    }

    private void WithSuppressedEvents(Action action) { _suppressEvents = true; try { action(); } finally { _suppressEvents = false; } }

    private void ApplyUpdatedHost(HostItem updated, string message)
    {
        _host = updated; _loadedHostId = updated.Id;
        RenderHeaderAndMatrix(updated); RenderRulesList(); RenderSudoState(); UpdateAdvancedToggleLabel();
        HostUpdated?.Invoke(updated); StatusMessage?.Invoke(message);
    }

    private void SetBusy(bool busy, string? statusText = null)
    {
        _isBusy = busy;
        TxtStatus.Text = statusText ?? "";
        TxtStatus.Visibility = busy && !string.IsNullOrWhiteSpace(statusText) ? Visibility.Visible : Visibility.Collapsed;
        foreach (var r in TierRadios()) r.IsEnabled = !busy;
        BtnAddRule.IsEnabled = BtnSavePaths.IsEnabled = BtnSaveTransport.IsEnabled = !busy;
        BtnAddBastionStep.IsEnabled = !busy && _bastionSteps.Count < HostSecurityValidator.MaxBastionSteps;
        RenderSudoState();
    }

    private void ShowError(string message) { TxtError.Text = message; ErrorBanner.Visibility = Visibility.Visible; }
    private void ClearError() { TxtError.Text = ""; ErrorBanner.Visibility = Visibility.Collapsed; }
    private void OnDismissErrorClick(object sender, RoutedEventArgs e) => ClearError();
    private static void AddAt(Grid grid, UIElement child, int col) { Grid.SetColumn(child, col); grid.Children.Add(child); }

    private static Border MakePill(string text, string bgKey, string fgKey)
    {
        var tb = new TextBlock { Text = text, FontSize = 10.5, FontWeight = FontWeights.Medium, VerticalAlignment = VerticalAlignment.Center };
        tb.SetResourceReference(TextBlock.ForegroundProperty, fgKey);
        var b = new Border { CornerRadius = new CornerRadius(4), Padding = new Thickness(6, 1.5, 6, 1.5), Margin = new Thickness(0, 0, 5, 0), VerticalAlignment = VerticalAlignment.Center, Child = tb };
        b.SetResourceReference(Border.BackgroundProperty, bgKey);
        return b;
    }

    private static Border MakeRowCard(UIElement child, Thickness padding, double bottomMargin)
    {
        var row = new Border { CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(1), Padding = padding, Margin = new Thickness(0, 0, 0, bottomMargin), Child = child };
        row.SetResourceReference(Border.BackgroundProperty, "CanvasSurfaceBgBrush");
        row.SetResourceReference(Border.BorderBrushProperty, "CardDividerBrush");
        return row;
    }

    private static UiButton MakeIconButton(SymbolRegular symbol, string tooltip, string fgKey, double size, bool enabled, Action onClick)
    {
        var icon = new SymbolIcon(symbol) { FontSize = size >= 26 ? 13 : 12 };
        icon.SetResourceReference(SymbolIcon.ForegroundProperty, fgKey);
        var btn = new UiButton { Appearance = ControlAppearance.Transparent, BorderThickness = new Thickness(0), Icon = icon, Width = size, Height = size, Padding = new Thickness(0), ToolTip = tooltip, IsEnabled = enabled, VerticalAlignment = VerticalAlignment.Center };
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private static UiTextBox MakeCompactTextBox(string text, string placeholder, bool mono, Action<string> onChanged, string? tooltip = null)
    {
        var box = new UiTextBox { Text = text, PlaceholderText = placeholder, ToolTip = tooltip, Height = 30, FontSize = 11.5, Padding = new Thickness(8, 3, 8, 3), VerticalContentAlignment = VerticalAlignment.Center, ClearButtonEnabled = false };
        if (mono) box.SetResourceReference(Control.FontFamilyProperty, "MonoFont");
        box.TextChanged += (_, _) => onChanged(box.Text);
        return box;
    }
}
