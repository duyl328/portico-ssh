using System.Windows;
using System.Windows.Controls;
using Portico.Windows.Dialogs;
using Portico.Windows.Models;

namespace Portico.Windows.Views;

/// <summary>
/// Dialog-driven CRUD and quick-add RPC actions for <see cref="CommandsView"/>
/// (atomic commands, playbooks, and 5-level scoped security policies).
/// </summary>
public partial class CommandsView
{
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

        var steps = ResolveStepCommandIds(stepsDlg.Value);
        if (steps.Count == 0)
        {
            ToastRequested?.Invoke("未匹配到有效的原子指令名称");
            return;
        }

        try
        {
            await _client.CallRawAsync(
                "cmd.playbook_update",
                BuildPlaybookPayload(nameDlg.Value.Trim(), descDlg.Value.Trim(), steps, pb.Id));
            ToastRequested?.Invoke($"已更新组合流程「{nameDlg.Value.Trim()}」");
            await RefreshAsync();
        }
        catch (Exception ex) { ToastRequested?.Invoke($"更新流程失败: {ex.Message}"); }
    }

    private List<string> ResolveStepCommandIds(string rawCommaSeparated)
    {
        var stepNames = rawCommaSeparated.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var steps = new List<string>();
        foreach (string sn in stepNames)
        {
            var matched = _commands.FirstOrDefault(c => c.Name.Equals(sn, StringComparison.OrdinalIgnoreCase) || c.Id == sn);
            if (matched is not null)
                steps.Add(matched.Id);
        }
        return steps;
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

        var steps = ResolveStepCommandIds(stepsDlg.Value);
        if (steps.Count == 0)
        {
            ToastRequested?.Invoke("未匹配到有效的原子指令名称");
            return;
        }

        try
        {
            await _client.CallRawAsync(
                "cmd.playbook_add",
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
        PolicyScopeModel? scope = ResolveQuickAddScope(scopeType);
        if (scope is null) return;

        string risk = (PolicyRiskCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "high_risk";
        string effect = (PolicyEffectCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? PolicyEffectHelper.Ask;
        string reason = PolicyReasonBox.Text.Trim();

        await SavePolicyRuleAsync(pat, risk, reason, scope, effect);
        PolicyPatternBox.Clear();
        PolicyReasonBox.Clear();
        if (scopeType is "group" or "tag")
            PolicyScopeValueBox.Clear();
    }

    private PolicyScopeModel? ResolveQuickAddScope(string scopeType)
    {
        switch (scopeType)
        {
            case "tier":
                string tier = (PolicyScopeTierCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? HostTierHelper.Prod;
                return PolicyScopeModel.ForTier(tier);
            case "group":
                string grp = PolicyScopeValueBox.Text.Trim();
                if (string.IsNullOrEmpty(grp)) { ToastRequested?.Invoke("请输入目标分组名称"); return null; }
                return PolicyScopeModel.ForGroup(grp);
            case "tag":
                string tag = PolicyScopeValueBox.Text.Trim().TrimStart('#').Trim();
                if (string.IsNullOrEmpty(tag)) { ToastRequested?.Invoke("请输入目标标签名称"); return null; }
                return PolicyScopeModel.ForTag(tag);
            case "host":
                string hostVal = (PolicyScopeHostCombo.Text ?? "").Trim();
                if (string.IsNullOrEmpty(hostVal)) { ToastRequested?.Invoke("请选择或输入目标主机名称"); return null; }
                return PolicyScopeModel.ForHost(hostVal);
            default:
                return PolicyScopeModel.Global();
        }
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
}
