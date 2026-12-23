using System.Windows;
using System.Windows.Controls;
using Portico.Windows.Models;

namespace Portico.Windows.Controls;

/// <summary>
/// Builds restrained Fluent 2 host security tier badges (DEV / STG / PROD / HW / RO)
/// strictly using DynamicResource references so Light/Dark theme switches update live.
/// </summary>
public static class HostTierBadgeFactory
{
    public static Border Create(string? rawTier, bool compact = true)
    {
        string tier = HostTierHelper.Normalize(rawTier);
        (string bgKey, string fgKey) = tier switch
        {
            HostTierHelper.Staging => ("LatencyPillBgBrush", "GpuAccentBrush"),
            HostTierHelper.Prod => ("BadgeWarnBgBrush", "BadgeWarnFgBrush"),
            HostTierHelper.Hardware => ("HandoverSoftBrush", "HandoverBrush"),
            HostTierHelper.ReadOnly => ("BadgeDangerBgBrush", "BadgeDangerFgBrush"),
            _ => ("LatencyPillBgBrush", "LatencyPillFgBrush")
        };

        var label = new TextBlock
        {
            Text = HostTierHelper.ShortBadge(tier),
            FontSize = compact ? 10 : 11,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        label.SetResourceReference(TextBlock.ForegroundProperty, fgKey);

        var badge = new Border
        {
            CornerRadius = new CornerRadius(4),
            Padding = compact ? new Thickness(5, 1, 5, 1) : new Thickness(7, 2, 7, 2),
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = $"{HostTierHelper.DisplayName(tier)} · {HostTierHelper.PresetSubtitle(tier)}",
            Child = label
        };
        badge.SetResourceReference(Border.BackgroundProperty, bgKey);
        return badge;
    }
}
