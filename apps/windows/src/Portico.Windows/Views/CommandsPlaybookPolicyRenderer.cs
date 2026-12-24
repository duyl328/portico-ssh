using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Portico.Windows.Models;
using Wpf.Ui.Controls;
using TextBlock = System.Windows.Controls.TextBlock;

namespace Portico.Windows.Views;

internal sealed record PlaybookCallbacks(
    Func<PlaybookItem, Task> OnRun,
    Func<PlaybookItem, Task> OnEdit,
    Func<PlaybookItem, Task> OnRemove,
    Action<string, string> OnCopyText);

internal sealed record PolicyRuleCallbacks(
    Func<PolicyRuleItem, Task> OnRemove,
    Action<string, string> OnCopyText);

/// <summary>
/// Renders Playbooks and Scoped Security Policy rules as independent 60-64px Fluent 2
/// <see cref="CardControl"/> row cards (4px spacing) with constrained Grid truncation,
/// quiet normal classification/scope tags, amber/crimson strictly for risk/approval/deny
/// alerts, max 1 frameless right ghost action, hover-reveal secondary controls, and ContextMenu.
/// </summary>
internal static class CommandsPlaybookPolicyRenderer
{
    public static void RenderPlaybooks(
        Panel panel,
        IReadOnlyList<PlaybookItem> playbooks,
        IReadOnlyList<AtomicCommandItem> commands,
        PlaybookCallbacks cb)
    {
        panel.Children.Clear();
        if (playbooks.Count == 0)
        {
            panel.Children.Add(CommandsAtomicRenderer.BuildEmptyCard(
                "尚未配置组合流程（Playbook）。可将多条原子指令串成标准诊断或发布步骤。"));
            return;
        }

        foreach (var pb in playbooks)
            panel.Children.Add(BuildPlaybookCard(pb, commands, cb));
    }

    public static void RenderPolicies(
        Panel panel,
        IReadOnlyList<PolicyRuleItem> rules,
        PolicyRuleCallbacks cb)
    {
        panel.Children.Clear();
        if (rules.Count == 0)
        {
            panel.Children.Add(CommandsAtomicRenderer.BuildEmptyCard(
                "暂无自定义策略规则（内置 L1/L2/L3 风险分析器已启用）。可在上方快捷栏按 5 级作用域与执行动作添加规则。"));
            return;
        }

        var ordered = rules
            .OrderByDescending(r => r.EffectiveScope.Specificity)
            .ThenBy(r => r.Pattern, StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (var rule in ordered)
            panel.Children.Add(BuildPolicyCard(rule, cb));
    }

    private static CardControl BuildPlaybookCard(
        PlaybookItem pb,
        IReadOnlyList<AtomicCommandItem> commands,
        PlaybookCallbacks cb)
    {
        string stepSummary = string.Join(" → ", pb.Steps.Select(s =>
            commands.FirstOrDefault(c => c.Id == s.CommandId || c.Name == s.CommandId)?.Name ?? s.CommandId));

        var headerGrid = new Grid { Margin = new Thickness(0, 0, 10, 0) };
        var bodyGrid = new Grid();
        bodyGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        bodyGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var iconBox = CommandsAtomicRenderer.BuildLeadingIconBox(SymbolRegular.ArrowSync20);
        Grid.SetColumn(iconBox, 0);
        bodyGrid.Children.Add(iconBox);

        var infoStack = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(12, 0, 0, 0)
        };

        var titleRow = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center
        };
        titleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        titleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var nameText = FleetUiPrimitives.CreateBodyStrongText(pb.Name);
        nameText.TextTrimming = TextTrimming.CharacterEllipsis;
        nameText.ToolTip = pb.Name;
        Grid.SetColumn(nameText, 0);
        titleRow.Children.Add(nameText);

        var tags = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };
        tags.Children.Add(FleetUiPrimitives.CreateSubtleTag(
            $"{pb.Steps.Count} 步",
            bgKey: "QuietTierBgBrush",
            fgKey: "TextFillColorSecondaryBrush",
            borderBrushKey: "QuietTierBorderBrush",
            tabular: true));

        if (pb.Steps.Any(s => s.StopOnError))
        {
            tags.Children.Add(FleetUiPrimitives.CreateSubtleTag(
                "遇错中止",
                bgKey: "QuietTierBgBrush",
                fgKey: "TextFillColorSecondaryBrush",
                borderBrushKey: "QuietTierBorderBrush"));
        }

        Grid.SetColumn(tags, 1);
        titleRow.Children.Add(tags);
        infoStack.Children.Add(titleRow);

        if (!string.IsNullOrWhiteSpace(pb.Description))
        {
            var descBlock = FleetUiPrimitives.CreateCaptionText(pb.Description.Trim(), mono: false, muted: false);
            descBlock.TextTrimming = TextTrimming.CharacterEllipsis;
            descBlock.Margin = new Thickness(0, 2, 0, 0);
            descBlock.ToolTip = pb.Description.Trim();
            infoStack.Children.Add(descBlock);
        }

        if (!string.IsNullOrWhiteSpace(stepSummary))
        {
            var stepsBlock = FleetUiPrimitives.CreateCaptionText(stepSummary, mono: false, muted: true, tabular: true);
            stepsBlock.TextTrimming = TextTrimming.CharacterEllipsis;
            stepsBlock.Margin = new Thickness(0, 2, 0, 0);
            stepsBlock.ToolTip = stepSummary;
            infoStack.Children.Add(stepsBlock);
        }

        Grid.SetColumn(infoStack, 1);
        bodyGrid.Children.Add(infoStack);
        headerGrid.Children.Add(bodyGrid);

        var btnRun = CommandsAtomicRenderer.BuildGhostPrimaryButton(
            "运行流程",
            $"BtnPlaybookRun_{pb.Name}",
            $"在目标主机运行组合流程 {pb.Name}",
            () => cb.OnRun(pb));

        var card = new CardControl
        {
            Header = headerGrid,
            Content = btnRun,
            MinHeight = 62,
            Padding = new Thickness(14, 10, 14, 10),
            CornerRadius = new CornerRadius(6),
            Margin = new Thickness(0, 0, 0, 4),
            ContextMenu = BuildPlaybookContextMenu(pb, stepSummary, cb)
        };
        AutomationProperties.SetAutomationId(card, $"PlaybookCard_{pb.Name}");

        var hoverTools = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };
        hoverTools.Children.Add(CommandsAtomicRenderer.BuildHoverSubtleButton(
            "编辑",
            $"BtnPlaybookEdit_{pb.Name}",
            $"编辑组合流程 {pb.Name}",
            danger: false,
            () => cb.OnEdit(pb)));
        hoverTools.Children.Add(CommandsAtomicRenderer.BuildHoverSubtleButton(
            "删除",
            $"BtnPlaybookDelete_{pb.Name}",
            $"删除组合流程 {pb.Name}",
            danger: true,
            () => cb.OnRemove(pb)));

        var overlay = FleetUiPrimitives.CreateCardHeaderOverlay(card, hoverTools);
        overlay.VerticalAlignment = VerticalAlignment.Center;
        AutomationProperties.SetAutomationId(overlay, $"PlaybookHoverOverlay_{pb.Name}");
        headerGrid.Children.Add(overlay);

        return card;
    }

    private static CardControl BuildPolicyCard(PolicyRuleItem rule, PolicyRuleCallbacks cb)
    {
        string effectiveEffect = string.IsNullOrWhiteSpace(rule.Effect)
            ? (rule.RiskLevel.Contains("read", StringComparison.OrdinalIgnoreCase)
                ? PolicyEffectHelper.Allow
                : PolicyEffectHelper.Ask)
            : PolicyEffectHelper.Normalize(rule.Effect);

        var headerGrid = new Grid { Margin = new Thickness(0, 0, 10, 0) };
        var bodyGrid = new Grid();
        bodyGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        bodyGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        bool isDanger = effectiveEffect == PolicyEffectHelper.Deny
                        || rule.RiskLevel.Contains("high", StringComparison.OrdinalIgnoreCase);
        var iconBox = CommandsAtomicRenderer.BuildLeadingIconBox(
            isDanger ? SymbolRegular.ShieldError20 : SymbolRegular.LockClosed20,
            isDanger ? "StatusDangerBrush" : "TextFillColorSecondaryBrush");
        Grid.SetColumn(iconBox, 0);
        bodyGrid.Children.Add(iconBox);

        var infoStack = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(12, 0, 0, 0)
        };

        var titleRow = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center
        };
        titleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        titleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        // Command match pattern is a Shell command code snippet (sole MonoFont element on policy card)
        var patternCode = CommandsAtomicRenderer.BuildCommandCodeBlock(
            rule.Pattern,
            $"PolicyPattern_{rule.Id}",
            bold: true);
        patternCode.Margin = new Thickness(0);
        Grid.SetColumn(patternCode, 0);
        titleRow.Children.Add(patternCode);

        var tags = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };
        // Scope pill: quiet neutral gray across all 5 scope tiers (global / tier / group / tag / host)
        tags.Children.Add(FleetUiPrimitives.CreateSubtleTag(
            rule.EffectiveScope.DisplayLabel,
            bgKey: "QuietTierBgBrush",
            fgKey: "TextFillColorSecondaryBrush",
            borderBrushKey: "QuietTierBorderBrush",
            tabular: true));
        tags.Children.Add(BuildEffectPill(effectiveEffect));
        tags.Children.Add(CommandsAtomicRenderer.BuildRiskPill(rule.RiskLevel));

        Grid.SetColumn(tags, 1);
        titleRow.Children.Add(tags);
        infoStack.Children.Add(titleRow);

        if (!string.IsNullOrWhiteSpace(rule.Reason))
        {
            var reasonBlock = FleetUiPrimitives.CreateCaptionText(rule.Reason.Trim(), mono: false, muted: false);
            reasonBlock.TextTrimming = TextTrimming.CharacterEllipsis;
            reasonBlock.Margin = new Thickness(0, 4, 0, 0);
            reasonBlock.ToolTip = rule.Reason.Trim();
            infoStack.Children.Add(reasonBlock);
        }

        Grid.SetColumn(infoStack, 1);
        bodyGrid.Children.Add(infoStack);
        headerGrid.Children.Add(bodyGrid);

        var btnDelete = CommandsAtomicRenderer.BuildGhostPrimaryButton(
            "删除",
            $"BtnPolicyDelete_{rule.Id}",
            $"删除策略规则「{rule.Pattern}」",
            () => cb.OnRemove(rule),
            fgBrushKey: "StatusDangerBrush");

        var card = new CardControl
        {
            Header = headerGrid,
            Content = btnDelete,
            MinHeight = 60,
            Padding = new Thickness(14, 10, 14, 10),
            CornerRadius = new CornerRadius(6),
            Margin = new Thickness(0, 0, 0, 4),
            ContextMenu = BuildPolicyContextMenu(rule, cb)
        };
        AutomationProperties.SetAutomationId(card, $"PolicyCard_{rule.Id}");
        return card;
    }

    private static Border BuildEffectPill(string effect)
    {
        string normalized = PolicyEffectHelper.Normalize(effect);
        if (normalized == PolicyEffectHelper.Allow)
        {
            return FleetUiPrimitives.CreateSubtleTag(
                PolicyEffectHelper.DisplayName(normalized),
                bgKey: "QuietLatencyBgBrush",
                fgKey: "TextFillColorSecondaryBrush",
                dotBrushKey: "StatusOnlineBrush",
                tabular: true);
        }

        (string bgKey, string fgKey) = normalized switch
        {
            PolicyEffectHelper.Deny => ("StatusDangerBgBrush", "StatusDangerBrush"),
            PolicyEffectHelper.HandoverOnly => ("HandoverSoftBrush", "HandoverBrush"),
            _ => ("StatusWarnBgBrush", "StatusWarnBrush")
        };

        return FleetUiPrimitives.CreateSubtleTag(
            PolicyEffectHelper.DisplayName(normalized),
            bgKey: bgKey,
            fgKey: fgKey,
            bold: true,
            tabular: true);
    }

    private static ContextMenu BuildPlaybookContextMenu(
        PlaybookItem pb,
        string stepSummary,
        PlaybookCallbacks cb)
    {
        var menu = new ContextMenu();
        menu.Items.Add(CommandsAtomicRenderer.MakeMenuItem(
            "运行组合流程", SymbolRegular.WindowConsole20, () => _ = cb.OnRun(pb)));
        menu.Items.Add(CommandsAtomicRenderer.MakeMenuItem(
            "编辑流程", SymbolRegular.Edit20, () => _ = cb.OnEdit(pb)));
        if (!string.IsNullOrWhiteSpace(stepSummary))
        {
            menu.Items.Add(CommandsAtomicRenderer.MakeMenuItem(
                "复制步骤清单", SymbolRegular.Copy16, () => cb.OnCopyText(stepSummary, $"已复制「{pb.Name}」步骤清单")));
        }
        menu.Items.Add(new Separator());
        menu.Items.Add(CommandsAtomicRenderer.MakeMenuItem(
            "删除流程", SymbolRegular.Delete20, () => _ = cb.OnRemove(pb), danger: true));
        return menu;
    }

    private static ContextMenu BuildPolicyContextMenu(PolicyRuleItem rule, PolicyRuleCallbacks cb)
    {
        var menu = new ContextMenu();
        menu.Items.Add(CommandsAtomicRenderer.MakeMenuItem(
            "复制匹配模式", SymbolRegular.Copy16, () => cb.OnCopyText(rule.Pattern, $"已复制匹配模式「{rule.Pattern}」")));
        menu.Items.Add(new Separator());
        menu.Items.Add(CommandsAtomicRenderer.MakeMenuItem(
            "删除策略规则", SymbolRegular.Delete20, () => _ = cb.OnRemove(rule), danger: true));
        return menu;
    }
}
