using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Portico.Windows.Models;

namespace Portico.Windows.Controls;

/// <summary>
/// Builds restrained Fluent 2 host security tier badges (DEV / STG / PROD / HW / RO)
/// strictly using DynamicResource references so Light/Dark theme switches update live.
/// </summary>
public static class HostTierBadgeFactory
{
    public const string BackgroundBrushKey = "QuietTierBgBrush";
    public const string BorderBrushKey = "QuietTierBorderBrush";
    public const string ForegroundBrushKey = "TextFillColorSecondaryBrush";

    public static Border Create(string? rawTier, bool compact = true)
    {
        string tier = HostTierHelper.Normalize(rawTier);

        // Healthy State is Quiet: environment tier tags (DEV / STG / PROD / HW / RO)
        // stay neutral muted gray with a hairline border so amber/crimson are 100%
        // reserved for real faults, exited containers, auth/fingerprint alerts & AI approvals.
        var label = new TextBlock
        {
            Text = HostTierHelper.ShortBadge(tier),
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        label.SetResourceReference(TextBlock.FontFamilyProperty, "UiFont");
        label.SetResourceReference(TextBlock.ForegroundProperty, ForegroundBrushKey);

        var badge = new Border
        {
            CornerRadius = new CornerRadius(4),
            BorderThickness = new Thickness(1),
            Padding = compact ? new Thickness(6, 1, 6, 1) : new Thickness(8, 2, 8, 2),
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = $"{HostTierHelper.DisplayName(tier)} · {HostTierHelper.PresetSubtitle(tier)}",
            UseLayoutRounding = true,
            SnapsToDevicePixels = true,
            Child = label
        };
        AutomationProperties.SetAutomationId(badge, $"HostTierBadge_{tier}");
        badge.SetResourceReference(Border.BackgroundProperty, BackgroundBrushKey);
        badge.SetResourceReference(Border.BorderBrushProperty, BorderBrushKey);
        return badge;
    }
}
