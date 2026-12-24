using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using Portico.Windows.Controls;
using Portico.Windows.Models;
using Portico.Windows.Themes;

namespace Portico.Windows.Tests;

internal static class Fluent2CleanupAndTierBadgeTests
{
    private static readonly string[] DeletedRingBrushKeys =
    [
        "RingNormalBrush",
        "RingNormalTextBrush",
        "RingWarnBrush",
        "RingWarnTextBrush",
        "RingDangerBrush",
        "RingDangerTextBrush",
        "RingDualInnerBrush",
        "RingDualInnerTextBrush",
        "RingDualOuterBrush",
        "RingDualOuterTextBrush",
        "RingTrackBrush",
        "RingEmptyDashBrush"
    ];

    public static void RunOnSta(Application app, Action<bool, string> assert)
    {
        // 1. Verify obsolete MetricRingControl is permanently removed from Portico.Windows assembly
        assert(typeof(HostTierBadgeFactory).Assembly.GetType("Portico.Windows.Controls.MetricRingControl") is null,
            "Legacy MetricRingControl type must be permanently deleted");

        // 2. Verify deprecated segmented style aliases are removed from CommonStyles.xaml
        assert(app.TryFindResource("SegmentedPillBorder") is null,
            "Deprecated style alias 'SegmentedPillBorder' must be deleted from CommonStyles.xaml");
        assert(app.TryFindResource("SegmentedButton") is null,
            "Deprecated style alias 'SegmentedButton' must be deleted from CommonStyles.xaml");

        // 3. Verify all 12 deprecated Ring*Brush keys are deleted from both LightTheme.xaml and DarkTheme.xaml
        foreach (var mode in new[] { AppThemeMode.Light, AppThemeMode.Dark })
        {
            ThemeManager.Apply(mode, app);
            foreach (string ringKey in DeletedRingBrushKeys)
            {
                assert(app.TryFindResource(ringKey) is null,
                    $"Deprecated ring brush '{ringKey}' must be deleted in {mode} theme");
            }
        }

        // 4. Verify HostTierBadgeFactory enforces Phase 2 Quiet Healthy State across all tiers and live Light/Dark switches
        string?[] tierInputs = [HostTierHelper.Dev, HostTierHelper.Staging, HostTierHelper.Prod, HostTierHelper.Hardware, HostTierHelper.ReadOnly, null, "custom-tier"];

        ThemeManager.Apply(AppThemeMode.Light, app);
        var lightQuietBg = (app.FindResource(HostTierBadgeFactory.BackgroundBrushKey) as SolidColorBrush)?.Color;
        var lightQuietBorder = (app.FindResource(HostTierBadgeFactory.BorderBrushKey) as SolidColorBrush)?.Color;
        var lightQuietFg = (app.FindResource(HostTierBadgeFactory.ForegroundBrushKey) as SolidColorBrush)?.Color;
        assert(lightQuietBg.HasValue && lightQuietBorder.HasValue && lightQuietFg.HasValue,
            "Light theme must define QuietTierBgBrush, QuietTierBorderBrush, and TextFillColorSecondaryBrush");

        // Mount inside a MonoFont container in a live offscreen Window so DynamicResource updates propagate accurately
        var monoHost = new StackPanel();
        monoHost.SetResourceReference(TextBlock.FontFamilyProperty, "MonoFont");
        var badges = new List<(string Tier, Border Badge, TextBlock Label)>();
        foreach (string? rawTier in tierInputs)
        {
            string expectedTier = HostTierHelper.Normalize(rawTier);
            Border badge = HostTierBadgeFactory.Create(rawTier, compact: true);
            var label = badge.Child as TextBlock;
            assert(label is not null, $"HostTierBadgeFactory.Create('{rawTier ?? "<null>"}') must contain a TextBlock child");
            assert(label!.Text == HostTierHelper.ShortBadge(expectedTier),
                $"Expected short badge '{HostTierHelper.ShortBadge(expectedTier)}', got '{label.Text}'");
            assert(AutomationProperties.GetAutomationId(badge) == $"HostTierBadge_{expectedTier}",
                $"Expected AutomationId 'HostTierBadge_{expectedTier}'");
            assert(Math.Abs(label.FontSize - 12.0) < 0.01 && label.FontWeight == FontWeights.SemiBold,
                "HostTierBadgeFactory label must use 12px SemiBold Caption ramp");
            assert(Math.Abs(badge.BorderThickness.Left - 1.0) < 0.01 && Math.Abs(badge.CornerRadius.TopLeft - 4.0) < 0.01,
                "HostTierBadgeFactory border must be 1px hairline with 4px corner radius");

            monoHost.Children.Add(badge);
            badges.Add((expectedTier, badge, label));
        }

        var hostWin = new Window
        {
            Width = 320,
            Height = 200,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -32000,
            Top = -32000,
            ShowInTaskbar = false,
            ShowActivated = false,
            Content = monoHost
        };
        try
        {
            hostWin.Show();
            hostWin.UpdateLayout();

            foreach (var (tier, badge, label) in badges)
            {
                var resolvedFont = label.FontFamily?.Source ?? "";
                assert(!resolvedFont.Contains("Cascadia Mono", StringComparison.OrdinalIgnoreCase)
                       && !resolvedFont.Contains("Consolas", StringComparison.OrdinalIgnoreCase),
                    $"HostTierBadgeFactory must use UiFont rather than inheriting MonoFont (got '{resolvedFont}')");

                var bgColor = (badge.Background as SolidColorBrush)?.Color;
                var borderColor = (badge.BorderBrush as SolidColorBrush)?.Color;
                var fgColor = (label.Foreground as SolidColorBrush)?.Color;
                assert(bgColor == lightQuietBg && borderColor == lightQuietBorder && fgColor == lightQuietFg,
                    $"Tier '{tier}' must render quiet neutral gray in Light mode (never green/amber/crimson fill)");
            }

            // Verify DynamicResource live updates on Dark theme switch without re-instantiating badges
            ThemeManager.Apply(AppThemeMode.Dark, app);
            hostWin.UpdateLayout();
            var darkQuietBg = (app.FindResource(HostTierBadgeFactory.BackgroundBrushKey) as SolidColorBrush)?.Color;
            var darkQuietBorder = (app.FindResource(HostTierBadgeFactory.BorderBrushKey) as SolidColorBrush)?.Color;
            assert(darkQuietBg.HasValue && darkQuietBorder.HasValue && darkQuietBg != lightQuietBg,
                "QuietTierBgBrush must dynamically adapt between Light and Dark themes");

            foreach (var (tier, badge, _) in badges)
            {
                var switchedBg = (badge.Background as SolidColorBrush)?.Color;
                var switchedBorder = (badge.BorderBrush as SolidColorBrush)?.Color;
                assert(switchedBg == darkQuietBg && switchedBorder == darkQuietBorder,
                    $"Tier '{tier}' badge must update dynamically via SetResourceReference when switching to Dark mode");
            }
        }
        finally
        {
            hostWin.Close();
            ThemeManager.Apply(AppThemeMode.Light, app);
        }
    }
}
