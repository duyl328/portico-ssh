using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace Portico.Windows.Controls;

/// <summary>
/// Crisp brand-colored vector OS &amp; node icons for rapid visual scanning across mixed fleets.
/// Neutral/dark OS glyphs (macOS, generic Linux) dynamically track TextFillColorPrimaryBrush for Light/Dark contrast.
/// </summary>
public static class OsBadgeFactory
{
    private static readonly SolidColorBrush WindowsBlue = Freeze(Color.FromRgb(0x00, 0x78, 0xD4));
    private static readonly SolidColorBrush UbuntuOrange = Freeze(Color.FromRgb(0xE9, 0x54, 0x20));
    private static readonly SolidColorBrush DebianCrimson = Freeze(Color.FromRgb(0xD7, 0x0A, 0x53));
    private static readonly SolidColorBrush ArchBlue = Freeze(Color.FromRgb(0x17, 0x93, 0xD1));
    private static readonly SolidColorBrush EnterpriseBlue = Freeze(Color.FromRgb(0x3B, 0x82, 0xF6));
    private static readonly SolidColorBrush RouterTeal = Freeze(Color.FromRgb(0x0F, 0x76, 0x6E));

    private static SolidColorBrush Freeze(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    public static FrameworkElement Create(string? osHint, double size = 16)
    {
        string lower = (osHint ?? "").ToLowerInvariant();
        Geometry geom;
        bool filled;
        Brush? brandBrush = null;
        string tooltip;

        if (lower.Contains("windows") || lower.Contains("win"))
        {
            geom = Geometry.Parse("M 1.5 2.7 L 7.3 1.9 V 7.4 H 1.5 Z M 8.3 1.8 L 14.5 1 V 7.4 H 8.3 Z M 1.5 8.4 H 7.3 V 14.0 L 1.5 13.2 Z M 8.3 8.4 H 14.5 V 15 L 8.3 14.1 Z");
            filled = true;
            brandBrush = WindowsBlue;
            tooltip = string.IsNullOrWhiteSpace(osHint) ? "Windows" : osHint;
        }
        else if (lower.Contains("mac") || lower.Contains("darwin") || lower.Contains("osx"))
        {
            geom = Geometry.Parse("M 10.6 1.2 C 9.7 1.3 8.6 1.9 8.1 2.7 C 7.6 3.4 7.3 4.4 7.5 5.2 C 8.5 5.3 9.5 4.7 10.1 3.9 C 10.6 3.1 10.8 2.1 10.6 1.2 Z M 13.4 11.4 C 13.1 12.1 12.7 12.8 12.2 13.5 C 11.6 14.4 10.9 15.1 9.9 15.1 C 9.1 15.1 8.8 14.6 7.8 14.6 C 6.8 14.6 6.4 15.1 5.6 15.1 C 4.6 15.1 3.9 14.3 3.3 13.4 C 2.1 11.6 1.4 8.8 2.6 6.8 C 3.2 5.8 4.4 5.2 5.6 5.2 C 6.6 5.2 7.3 5.8 7.9 5.8 C 8.5 5.8 9.4 5.1 10.6 5.2 C 11.1 5.2 12.5 5.4 13.3 6.7 C 13.2 6.8 11.7 7.6 11.7 9.4 C 11.7 11.5 13.6 12.2 13.6 12.2 Z");
            filled = true;
            tooltip = string.IsNullOrWhiteSpace(osHint) ? "macOS" : osHint;
        }
        else if (lower.Contains("ubuntu"))
        {
            geom = Geometry.Parse("M 8 3.2 A 4.8 4.8 0 1 0 12.8 8 A 4.8 4.8 0 0 0 8 3.2 Z M 8 4.9 A 3.1 3.1 0 1 1 4.9 8 A 3.1 3.1 0 0 1 8 4.9 Z M 3.1 8 A 1.35 1.35 0 1 1 0.4 8 A 1.35 1.35 0 1 1 3.1 8 Z M 12.6 4.1 A 1.35 1.35 0 1 1 9.9 4.1 A 1.35 1.35 0 1 1 12.6 4.1 Z M 12.6 11.9 A 1.35 1.35 0 1 1 9.9 11.9 A 1.35 1.35 0 1 1 12.6 11.9 Z");
            filled = true;
            brandBrush = UbuntuOrange;
            tooltip = string.IsNullOrWhiteSpace(osHint) ? "Ubuntu" : osHint;
        }
        else if (lower.Contains("debian"))
        {
            geom = Geometry.Parse("M 8.2 14.5 C 4.1 13.9 1.6 10.4 2.1 6.4 C 2.6 3.1 5.5 1.2 8.7 1.6 C 11.6 2.0 13.7 4.4 13.4 7.2 C 13.1 9.5 11.2 11.0 9.0 10.8 C 7.2 10.6 6.0 9.1 6.2 7.4 C 6.4 6.1 7.6 5.2 8.9 5.5 C 9.9 5.7 10.5 6.6 10.2 7.6 C 10.0 8.3 9.3 8.7 8.6 8.5");
            filled = false;
            brandBrush = DebianCrimson;
            tooltip = string.IsNullOrWhiteSpace(osHint) ? "Debian" : osHint;
        }
        else if (lower.Contains("arch"))
        {
            geom = Geometry.Parse("M 8 1.2 C 7.1 3.5 6.4 4.9 5.3 6.9 C 6.0 7.6 6.8 8.1 7.8 8.4 C 6.7 8.1 5.8 7.7 5.0 7.2 C 3.8 9.4 2.7 11.4 1.5 14.6 C 3.5 13.4 5.2 12.7 6.8 12.4 C 6.7 12.0 6.7 11.6 6.7 11.1 C 6.7 9.9 7.3 9.1 8.0 9.1 C 8.7 9.1 9.3 9.9 9.3 11.1 C 9.3 11.6 9.2 12.0 9.2 12.4 C 10.8 12.7 12.5 13.4 14.5 14.6 C 12.4 9.7 10.3 5.5 8 1.2 Z");
            filled = true;
            brandBrush = ArchBlue;
            tooltip = string.IsNullOrWhiteSpace(osHint) ? "Arch Linux" : osHint;
        }
        else if (lower.Contains("centos") || lower.Contains("rocky") || lower.Contains("rhel") || lower.Contains("alma") || lower.Contains("fedora"))
        {
            geom = Geometry.Parse("M 8 1.5 L 14 5 V 11 L 8 14.5 L 2 11 V 5 Z M 8 4.4 L 11.2 8 L 8 11.6 L 4.8 8 Z");
            filled = false;
            brandBrush = EnterpriseBlue;
            tooltip = string.IsNullOrWhiteSpace(osHint) ? "Enterprise Linux" : osHint;
        }
        else if (lower.Contains("openwrt") || lower.Contains("router") || lower.Contains("lede") || lower.Contains("mikrotik"))
        {
            geom = Geometry.Parse("M 2 9.5 H 14 A 1.2 1.2 0 0 1 15.2 10.7 V 12.8 A 1.2 1.2 0 0 1 14 14 H 2 A 1.2 1.2 0 0 1 0.8 12.8 V 10.7 A 1.2 1.2 0 0 1 2 9.5 Z M 4.2 9.5 V 6.2 M 11.8 9.5 V 6.2 M 5.8 4.8 A 3.2 3.2 0 0 1 10.2 4.8 M 4.0 3.0 A 5.6 5.6 0 0 1 12.0 3.0 M 4 11.8 H 5.2 M 7 11.8 H 8.2");
            filled = false;
            brandBrush = RouterTeal;
            tooltip = string.IsNullOrWhiteSpace(osHint) ? "OpenWrt / Router" : osHint;
        }
        else
        {
            // Classic Linux / Server node (deep charcoal in Light, crisp slate in Dark)
            geom = Geometry.Parse("M 2.5 2.5 H 13.5 A 1 1 0 0 1 14.5 3.5 V 6.5 A 1 1 0 0 1 13.5 7.5 H 2.5 A 1 1 0 0 1 1.5 6.5 V 3.5 A 1 1 0 0 1 2.5 2.5 Z M 2.5 9.5 H 13.5 A 1 1 0 0 1 14.5 10.5 V 13.5 A 1 1 0 0 1 13.5 14.5 H 2.5 A 1 1 0 0 1 1.5 13.5 V 10.5 A 1 1 0 0 1 2.5 9.5 Z M 4.2 5 H 5.4 M 4.2 12 H 5.4");
            filled = false;
            tooltip = string.IsNullOrWhiteSpace(osHint) ? "Linux / Server" : osHint;
        }

        if (geom.CanFreeze)
            geom.Freeze();

        var path = new Path
        {
            Data = geom,
            Stretch = Stretch.Uniform,
            Width = size,
            Height = size,
            SnapsToDevicePixels = true
        };
        if (filled)
        {
            if (brandBrush is not null)
                path.Fill = brandBrush;
            else
                path.SetResourceReference(Shape.FillProperty, "TextFillColorPrimaryBrush");
        }
        else
        {
            if (brandBrush is not null)
                path.Stroke = brandBrush;
            else
                path.SetResourceReference(Shape.StrokeProperty, "TextFillColorPrimaryBrush");
            path.StrokeThickness = 1.55;
            path.StrokeStartLineCap = PenLineCap.Round;
            path.StrokeEndLineCap = PenLineCap.Round;
            path.StrokeLineJoin = PenLineJoin.Round;
        }

        return new Border
        {
            Width = size + 2,
            Height = size + 2,
            Background = Brushes.Transparent,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            ToolTip = tooltip,
            Child = path
        };
    }
}
