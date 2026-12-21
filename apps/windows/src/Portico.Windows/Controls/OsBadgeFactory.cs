using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Portico.Windows.Controls;

/// <summary>
/// Crisp OS badge icon matching macOS OsBadgeIcon using pure WPF vector Geometry paths.
/// </summary>
public static class OsBadgeFactory
{
    public static Border Create(string? osHint, double size = 18)
    {
        string lower = (osHint ?? "").ToLowerInvariant();
        string kind;
        Color bg;
        Color fg;

        if (lower.Contains("windows") || lower.Contains("win"))
        {
            kind = "Window";
            bg = Color.FromArgb(34, 14, 165, 233);
            fg = Color.FromRgb(2, 132, 199);
        }
        else if (lower.Contains("ubuntu"))
        {
            kind = "Desktop";
            bg = Color.FromArgb(36, 234, 88, 12);
            fg = Color.FromRgb(234, 88, 12);
        }
        else if (lower.Contains("debian"))
        {
            kind = "Server";
            bg = Color.FromArgb(34, 225, 29, 72);
            fg = Color.FromRgb(225, 29, 72);
        }
        else if (lower.Contains("openwrt") || lower.Contains("router"))
        {
            kind = "Router";
            bg = Color.FromArgb(34, 16, 185, 129);
            fg = Color.FromRgb(16, 185, 129);
        }
        else
        {
            kind = "Server";
            bg = Color.FromArgb(30, 100, 116, 139);
            fg = Color.FromRgb(100, 116, 139);
        }

        return new Border
        {
            Width = size,
            Height = size,
            CornerRadius = new CornerRadius(5),
            Background = new SolidColorBrush(bg),
            VerticalAlignment = VerticalAlignment.Center,
            Child = CrispIcon.Create(kind, Math.Max(10, size - 6), new SolidColorBrush(fg), stroke: 1.9)
        };
    }
}
