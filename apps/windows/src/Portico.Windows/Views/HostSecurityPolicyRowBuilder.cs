using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using Portico.Windows.Models;
using Wpf.Ui.Controls;
using TextBlock = System.Windows.Controls.TextBlock;
using UiButton = Wpf.Ui.Controls.Button;
using UiTextBox = Wpf.Ui.Controls.TextBox;

namespace Portico.Windows.Views;

internal sealed class BastionStepDraft
{
    public string Expect = "";
    public string Send = "";
    public string TimeoutText = "10000";
    public bool SendNewline = true;
}

/// <summary>
/// Builds native Fluent 2 row cards, permission pills, and bastion step editors
/// for <see cref="HostSecurityPolicyControl"/> under the strict 5-level Type Ramp.
/// </summary>
internal static class HostSecurityPolicyRowBuilder
{
    public static void ApplyPermissionPill(Border pill, TextBlock label, string text)
    {
        label.Text = text;
        (string bg, string fg) = text switch
        {
            "自动放行" or "允许范围内自动" => ("QuietTierBgBrush", "TextFillColorSecondaryBrush"),
            "弹窗审批" => ("StatusWarnBgBrush", "StatusWarnBrush"),
            "强制移交终端" => ("HandoverSoftBrush", "HandoverBrush"),
            "拒绝写入" or "拒绝高危" => ("StatusDangerBgBrush", "StatusDangerBrush"),
            _ when text.StartsWith("倒计时", StringComparison.Ordinal) => ("SubtleFillColorSecondaryBrush", "GpuAccentBrush"),
            _ => ("SubtleFillColorSecondaryBrush", "TextFillColorSecondaryBrush")
        };
        pill.SetResourceReference(Border.BackgroundProperty, bg);
        label.SetResourceReference(TextBlock.ForegroundProperty, fg);
    }

    public static CardControl BuildRuleRowCard(PolicyRuleItem rule, Action onDelete)
    {
        string eff = string.IsNullOrWhiteSpace(rule.Effect)
            ? rule.RiskLevel switch { "high_risk" => PolicyEffectHelper.Deny, "read_only" => PolicyEffectHelper.Allow, _ => PolicyEffectHelper.Ask }
            : PolicyEffectHelper.Normalize(rule.Effect);
        (string bg, string fg) = eff switch
        {
            PolicyEffectHelper.Allow => ("QuietTierBgBrush", "TextFillColorSecondaryBrush"),
            PolicyEffectHelper.CountdownAuto => ("SubtleFillColorSecondaryBrush", "GpuAccentBrush"),
            PolicyEffectHelper.HandoverOnly => ("HandoverSoftBrush", "HandoverBrush"),
            PolicyEffectHelper.Deny => ("StatusDangerBgBrush", "StatusDangerBrush"),
            _ => ("StatusWarnBgBrush", "StatusWarnBrush")
        };

        var header = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0)
        };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto, MaxWidth = 120 });

        var badges = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(-6, 0, 10, 0)
        };
        badges.Children.Add(FleetUiPrimitives.CreateSubtleTag(
            rule.EffectiveScope.DisplayLabel, "SubtleFillColorSecondaryBrush", "TextFillColorSecondaryBrush"));
        badges.Children.Add(FleetUiPrimitives.CreateSubtleTag(PolicyEffectHelper.DisplayName(eff), bg, fg, bold: true));
        Grid.SetColumn(badges, 0);
        header.Children.Add(badges);

        var pat = FleetUiPrimitives.CreateCaptionText(rule.Pattern, mono: true, muted: false);
        pat.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorPrimaryBrush");
        pat.TextTrimming = TextTrimming.CharacterEllipsis;
        Grid.SetColumn(pat, 1);
        header.Children.Add(pat);

        if (!string.IsNullOrWhiteSpace(rule.Reason))
        {
            var reason = FleetUiPrimitives.CreateCaptionText($" · {rule.Reason.Trim()}", muted: true);
            reason.TextTrimming = TextTrimming.CharacterEllipsis;
            Grid.SetColumn(reason, 2);
            header.Children.Add(reason);
        }

        var delBtn = FleetUiPrimitives.CreateSubtleIconButton(SymbolRegular.Delete20, "删除规则");
        delBtn.Click += (_, e) => { e.Handled = true; onDelete(); };

        var card = new CardControl
        {
            Header = header,
            Content = delBtn,
            MinHeight = 46,
            Padding = new Thickness(12, 8, 10, 8),
            Margin = new Thickness(0, 0, 0, 4),
            CornerRadius = new CornerRadius(6)
        };
        AutomationProperties.SetAutomationId(card, $"PolicyRuleCard_{rule.Id}");
        return card;
    }

    public static Border BuildBastionStepRow(
        BastionStepDraft step,
        int index,
        int totalCount,
        Action markDirty,
        Action<int, int> moveStep,
        Action<int> removeStep)
    {
        var grid = new Grid();
        foreach (var w in new GridLength[]
        {
            new(28), new(1.2, GridUnitType.Star), new(6), new(1.0, GridUnitType.Star),
            new(8), GridLength.Auto, new(8), new(80), new(6), GridLength.Auto
        })
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = w });

        var idxText = FleetUiPrimitives.CreateCaptionText($"#{index + 1}", mono: true, muted: true);
        idxText.FontWeight = FontWeights.SemiBold;
        AddAt(grid, idxText, 0);
        AddAt(grid, MakeCompactTextBox(step.Expect, "Expect（匹配提示，如 Opt>）", true, v => { step.Expect = v; markDirty(); }), 1);
        AddAt(grid, MakeCompactTextBox(step.Send, "Send（发送项，如 1）", true, v => { step.Send = v; markDirty(); }), 3);

        var nlCheck = new CheckBox { Content = "换行", IsChecked = step.SendNewline, FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
        nlCheck.Checked += (_, _) => { step.SendNewline = true; markDirty(); };
        nlCheck.Unchecked += (_, _) => { step.SendNewline = false; markDirty(); };
        AddAt(grid, nlCheck, 5);

        var timeoutBox = MakeCompactTextBox(step.TimeoutText, "超时 ms", true, v => { step.TimeoutText = v; markDirty(); }, "单步等待超时（500–120000 ms）");
        Typography.SetNumeralAlignment(timeoutBox, FontNumeralAlignment.Tabular);
        AddAt(grid, timeoutBox, 7);

        var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        actions.Children.Add(MakeStepIconButton(SymbolRegular.ArrowUp16, "上移", index > 0, () => moveStep(index, index - 1)));
        actions.Children.Add(MakeStepIconButton(SymbolRegular.ArrowDown16, "下移", index < totalCount - 1, () => moveStep(index, index + 1)));
        actions.Children.Add(MakeStepIconButton(SymbolRegular.Delete20, "删除步骤", true, () => removeStep(index)));
        AddAt(grid, actions, 9);

        var row = new Border
        {
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10, 7, 8, 7),
            Margin = new Thickness(0, 0, 0, 4),
            Child = grid
        };
        row.SetResourceReference(Border.BackgroundProperty, "CardBackgroundFillColorSecondaryBrush");
        row.SetResourceReference(Border.BorderBrushProperty, "CardStrokeColorDefaultBrush");
        return row;
    }

    private static void AddAt(Grid grid, UIElement child, int col)
    {
        Grid.SetColumn(child, col);
        grid.Children.Add(child);
    }

    private static UiButton MakeStepIconButton(SymbolRegular symbol, string tooltip, bool enabled, Action onClick)
    {
        var btn = FleetUiPrimitives.CreateSubtleIconButton(symbol, tooltip, enabled);
        btn.Width = 26;
        btn.Height = 26;
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private static UiTextBox MakeCompactTextBox(string text, string placeholder, bool mono, Action<string> onChanged, string? tooltip = null)
    {
        var box = new UiTextBox
        {
            Text = text,
            PlaceholderText = placeholder,
            ToolTip = tooltip,
            Height = 32,
            FontSize = 12,
            Padding = new Thickness(8, 4, 8, 4),
            VerticalContentAlignment = VerticalAlignment.Center,
            ClearButtonEnabled = false
        };
        if (mono) box.SetResourceReference(Control.FontFamilyProperty, "MonoFont");
        box.TextChanged += (_, _) => onChanged(box.Text);
        return box;
    }
}
