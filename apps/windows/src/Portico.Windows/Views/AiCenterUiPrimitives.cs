using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Shapes;
using Portico.Windows.Models;
using Wpf.Ui.Controls;

namespace Portico.Windows.Views;

/// <summary>
/// Shared Fluent 2 Phase 2 primitives for <see cref="AiCenterView"/>: Layer 2 cards, quiet healthy
/// status pills, neutral tags, multi-Agent attribution pills, session filter chips, and dark
/// monospace shell command boxes. Strictly uses DynamicResource via SetResourceReference (zero
/// hardcoded colors, zero FindResource, locked 5-level Type Ramp).
/// </summary>
internal static class AiCenterUiPrimitives
{
    public const double StatusDotSize = 6.0;

    public static Card CreateLayer2Card(Thickness padding, Thickness margin)
    {
        var card = new Card
        {
            Padding = padding,
            Margin = margin,
            UseLayoutRounding = true,
            SnapsToDevicePixels = true
        };
        card.SetResourceReference(FrameworkElement.StyleProperty, "FluentSurfaceCard");
        return card;
    }

    public static Card BuildEmptyCard(string message)
    {
        var card = CreateLayer2Card(new Thickness(20, 24, 20, 24), new Thickness(0));
        var tb = new System.Windows.Controls.TextBlock
        {
            Text = message,
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        tb.SetResourceReference(FrameworkElement.StyleProperty, "FluentCaptionMutedStyle");
        card.Content = tb;
        return card;
    }

    public static SymbolRegular ResolveAgentIcon(string agentKind) => AiAgentIdentityHelper.NormalizeKind(agentKind) switch
    {
        "antigravity" or "gemini-cli" => SymbolRegular.Sparkle20,
        "codex" or "cli" => SymbolRegular.WindowConsole20,
        "claude-code" or "cursor" or "windsurf" or "opencode" or "cline" or "zed" => SymbolRegular.Code20,
        _ => SymbolRegular.Link20
    };

    public static Border BuildQuietOnlinePill(string text, bool tabular = true)
    {
        var pill = new Border
        {
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(7, 2, 7, 2),
            BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Center,
            UseLayoutRounding = true,
            SnapsToDevicePixels = true
        };
        pill.SetResourceReference(Border.BackgroundProperty, "QuietLatencyBgBrush");
        pill.SetResourceReference(Border.BorderBrushProperty, "QuietTierBorderBrush");

        var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var dot = new Ellipse
        {
            Width = StatusDotSize,
            Height = StatusDotSize,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 5, 0)
        };
        dot.SetResourceReference(Shape.FillProperty, "StatusOnlineBrush");
        row.Children.Add(dot);

        var lbl = new System.Windows.Controls.TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center };
        lbl.SetResourceReference(FrameworkElement.StyleProperty, tabular ? "FluentTabularCaptionStyle" : "FluentCaptionStyle");
        lbl.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
        row.Children.Add(lbl);

        pill.Child = row;
        return pill;
    }

    public static Border BuildNeutralTagPill(string text, bool tabular = false, bool muted = false, bool bold = false)
    {
        var pill = new Border
        {
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(7, 2, 7, 2),
            BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Center,
            UseLayoutRounding = true,
            SnapsToDevicePixels = true
        };
        pill.SetResourceReference(Border.BackgroundProperty, "QuietTierBgBrush");
        pill.SetResourceReference(Border.BorderBrushProperty, "QuietTierBorderBrush");

        var lbl = new System.Windows.Controls.TextBlock
        {
            Text = text,
            FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal,
            VerticalAlignment = VerticalAlignment.Center
        };
        string styleKey = (tabular, muted) switch
        {
            (true, true) => "FluentTabularCaptionMutedStyle",
            (true, false) => "FluentTabularCaptionStyle",
            (false, true) => "FluentCaptionMutedStyle",
            _ => "FluentCaptionStyle"
        };
        lbl.SetResourceReference(FrameworkElement.StyleProperty, styleKey);
        pill.Child = lbl;
        return pill;
    }

    public static Border BuildTonePill(string text, string tone, out System.Windows.Controls.TextBlock label, bool tabular = true)
    {
        if (tone == "success")
        {
            var quiet = BuildQuietOnlinePill(text, tabular);
            label = (System.Windows.Controls.TextBlock)((StackPanel)quiet.Child).Children[1];
            return quiet;
        }

        if (tone is not ("warning" or "handover" or "danger"))
        {
            var neutral = BuildNeutralTagPill(text, tabular: tabular);
            label = (System.Windows.Controls.TextBlock)neutral.Child;
            return neutral;
        }

        (string bgKey, string fgKey) = tone switch
        {
            "warning" => ("StatusWarnBgBrush", "StatusWarnBrush"),
            "handover" => ("HandoverSoftBrush", "HandoverBrush"),
            _ => ("StatusDangerBgBrush", "StatusDangerBrush")
        };

        var pill = new Border
        {
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(7, 2, 7, 2),
            BorderThickness = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Center,
            UseLayoutRounding = true,
            SnapsToDevicePixels = true
        };
        pill.SetResourceReference(Border.BackgroundProperty, bgKey);

        label = new System.Windows.Controls.TextBlock
        {
            Text = text,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        label.SetResourceReference(FrameworkElement.StyleProperty, tabular ? "FluentTabularCaptionStyle" : "FluentCaptionStyle");
        label.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, fgKey);
        pill.Child = label;
        return pill;
    }

    public static Border BuildTonePill(string text, string tone, bool tabular = true)
        => BuildTonePill(text, tone, out _, tabular);

    public static Border BuildAgentAttributionPill(string agentKind, string displayName, string? sessionTag, bool isOnline)
    {
        var pill = new Border
        {
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(7, 2, 7, 2),
            BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Center,
            UseLayoutRounding = true,
            SnapsToDevicePixels = true
        };
        pill.SetResourceReference(Border.BackgroundProperty, "QuietTierBgBrush");
        pill.SetResourceReference(Border.BorderBrushProperty, "QuietTierBorderBrush");

        var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        if (isOnline)
        {
            var dot = new Ellipse
            {
                Width = StatusDotSize,
                Height = StatusDotSize,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 5, 0)
            };
            dot.SetResourceReference(Shape.FillProperty, "StatusOnlineBrush");
            row.Children.Add(dot);
        }
        else
        {
            var icon = new SymbolIcon(ResolveAgentIcon(agentKind))
            {
                FontSize = 13,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 4, 0)
            };
            icon.SetResourceReference(Control.ForegroundProperty, "TextFillColorSecondaryBrush");
            row.Children.Add(icon);
        }

        var nameTb = new System.Windows.Controls.TextBlock
        {
            Text = displayName,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        nameTb.SetResourceReference(FrameworkElement.StyleProperty, "FluentCaptionStyle");
        nameTb.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextFillColorPrimaryBrush");
        row.Children.Add(nameTb);

        if (!string.IsNullOrWhiteSpace(sessionTag))
        {
            var tagTb = new System.Windows.Controls.TextBlock
            {
                Text = $"· {sessionTag}",
                Margin = new Thickness(4, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            tagTb.SetResourceReference(FrameworkElement.StyleProperty, "FluentTabularCaptionMutedStyle");
            row.Children.Add(tagTb);
        }

        pill.Child = row;
        return pill;
    }

    public static Border BuildSessionFilterPill(
        string label,
        string agentKind,
        bool isOnline,
        bool isSelected,
        string automationId,
        Action onClick)
    {
        var border = new Border
        {
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(9, 3, 9, 3),
            Margin = new Thickness(0, 0, 6, 3),
            Cursor = Cursors.Hand,
            BorderThickness = new Thickness(1),
            UseLayoutRounding = true,
            SnapsToDevicePixels = true
        };
        AutomationProperties.SetAutomationId(border, automationId);
        border.SetResourceReference(Border.BackgroundProperty, isSelected ? "AccentSubtleBgBrush" : "QuietLatencyBgBrush");
        border.SetResourceReference(Border.BorderBrushProperty, isSelected ? "AccentFillColorDefaultBrush" : "QuietTierBorderBrush");

        var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        if (isOnline)
        {
            var dot = new Ellipse
            {
                Width = StatusDotSize,
                Height = StatusDotSize,
                Margin = new Thickness(0, 0, 5, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            dot.SetResourceReference(Shape.FillProperty, "StatusOnlineBrush");
            row.Children.Add(dot);
        }
        else if (agentKind != "all")
        {
            var icon = new SymbolIcon(ResolveAgentIcon(agentKind))
            {
                FontSize = 13,
                Margin = new Thickness(0, 0, 5, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            icon.SetResourceReference(Control.ForegroundProperty, isSelected ? "AccentFillColorDefaultBrush" : "TextFillColorSecondaryBrush");
            row.Children.Add(icon);
        }

        var tb = new System.Windows.Controls.TextBlock
        {
            Text = label,
            FontWeight = isSelected ? FontWeights.SemiBold : FontWeights.Normal,
            VerticalAlignment = VerticalAlignment.Center
        };
        tb.SetResourceReference(FrameworkElement.StyleProperty, "FluentTabularCaptionStyle");
        tb.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty,
            isSelected ? "TextFillColorPrimaryBrush" : "TextFillColorSecondaryBrush");
        row.Children.Add(tb);

        border.Child = row;
        border.MouseLeftButtonUp += (_, _) => onClick();
        return border;
    }

    public static Border BuildCommandCodeBox(
        string commandText,
        Thickness padding,
        Thickness margin,
        bool wrap,
        string automationId = "AiCommandCodeBox")
    {
        var box = new Border
        {
            CornerRadius = new CornerRadius(6),
            Padding = padding,
            Margin = margin
        };
        box.SetResourceReference(Border.BackgroundProperty, "TerminalBgBrush");
        AutomationProperties.SetAutomationId(box, automationId);

        var tb = new System.Windows.Controls.TextBlock
        {
            Text = commandText,
            TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap,
            TextTrimming = wrap ? TextTrimming.None : TextTrimming.CharacterEllipsis,
            ToolTip = wrap ? null : commandText
        };
        tb.SetResourceReference(FrameworkElement.StyleProperty, "FluentMonoCaptionStyle");
        tb.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TerminalFgBrush");
        box.Child = tb;
        return box;
    }
}
