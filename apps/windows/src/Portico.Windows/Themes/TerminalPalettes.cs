using System.Windows;
using System.Windows.Media;

namespace Portico.Windows.Themes;

public sealed record TerminalPaletteSpec(
    string Id,
    string Title,
    Color Background,
    Color Foreground,
    Color Caret,
    Color Accent,
    bool IsLight);

/// <summary>
/// Unified terminal chrome brushes derived from the resolved terminal palette.
/// Keeps dark palettes on crisp dark chrome even in Light app mode, and light palettes
/// (including Follow Theme in Light mode) on crisp light chrome even in Dark app mode.
/// </summary>
public sealed record TerminalChromePalette(
    bool IsLight,
    SolidColorBrush SurfaceBackground,
    SolidColorBrush SurfaceForeground,
    SolidColorBrush CaretBrush,
    SolidColorBrush ChromeBarBackground,
    SolidColorBrush StatusBarBackground,
    SolidColorBrush ChromeBorderBrush,
    SolidColorBrush HoverBackground,
    SolidColorBrush PressedBackground,
    SolidColorBrush TabActiveBackground,
    SolidColorBrush TabActiveBorder,
    SolidColorBrush PillTrackBackground,
    SolidColorBrush TextPrimary,
    SolidColorBrush TextSecondary,
    SolidColorBrush TextMuted,
    SolidColorBrush ButtonHoverForeground,
    SolidColorBrush ButtonPressedForeground,
    SolidColorBrush ConPtyOnlineBackground,
    SolidColorBrush ConPtyOnlineForeground,
    SolidColorBrush ConPtyWarnBackground,
    SolidColorBrush ConPtyWarnForeground,
    SolidColorBrush ConPtyDangerBackground,
    SolidColorBrush ConPtyDangerForeground,
    SolidColorBrush ConPtyAccentBackground,
    SolidColorBrush ConPtyAccentForeground);

/// <summary>
/// Six curated terminal color themes matching Portico macOS SwiftTerm palettes,
/// with automatic Follow Theme resolution against the effective Windows Light/Dark mode.
/// </summary>
public static class TerminalPalettes
{
    public const string FollowThemeId = "auto";

    public static readonly IReadOnlyList<TerminalPaletteSpec> All =
    [
        new("auto", "Follow Theme", Hex(0x15171C), Hex(0xE7EBF1), Hex(0x73CCC7), Hex(0x34D399), false),
        new("obsidian", "Obsidian Night", Hex(0x15171C), Hex(0xE7EBF1), Hex(0x73CCC7), Hex(0x34D399), false),
        new("midnight", "Midnight Ink", Hex(0x0B0D12), Hex(0xEDF2F7), Hex(0x7AA2F7), Hex(0x9ECE6A), false),
        new("nord", "Nord Frost", Hex(0x2E3440), Hex(0xECEFF4), Hex(0x88C0D0), Hex(0xA3BE8C), false),
        new("paper_light", "Paper Light", Hex(0xF8F9FB), Hex(0x1E2430), Hex(0x0E7490), Hex(0x059669), true),
        new("solarized_light", "Solarized Sand", Hex(0xFDF6E3), Hex(0x37474F), Hex(0x268BD2), Hex(0x859900), true)
    ];

    public static bool IsFollowTheme(string? themeId)
    {
        string id = (themeId ?? FollowThemeId).Trim().ToLowerInvariant();
        return id is "" or "auto" or "follow" or "follow_theme" or "system";
    }

    public static TerminalPaletteSpec Resolve(string? themeId, AppThemeMode effectiveAppTheme)
    {
        if (IsFollowTheme(themeId))
        {
            return effectiveAppTheme == AppThemeMode.Light
                ? All.First(p => p.Id == "paper_light")
                : All.First(p => p.Id == "obsidian");
        }

        string id = themeId!.Trim().ToLowerInvariant();
        return All.FirstOrDefault(p => p.Id == id) ?? All[1];
    }

    public static TerminalChromePalette ResolveChrome(string? themeId, AppThemeMode effectiveAppTheme)
        => ResolveChrome(Resolve(themeId, effectiveAppTheme));

    public static TerminalChromePalette ResolveChrome(TerminalPaletteSpec palette)
    {
        if (palette.IsLight)
        {
            return new TerminalChromePalette(
                IsLight: true,
                SurfaceBackground: Freeze(palette.Background),
                SurfaceForeground: Freeze(palette.Foreground),
                CaretBrush: Freeze(palette.Caret),
                ChromeBarBackground: Freeze(Color.FromArgb(0x08, 0x00, 0x00, 0x00)),
                StatusBarBackground: Freeze(Color.FromArgb(0x0C, 0x00, 0x00, 0x00)),
                ChromeBorderBrush: Freeze(Color.FromArgb(0x14, 0x00, 0x00, 0x00)),
                HoverBackground: Freeze(Color.FromArgb(0x10, 0x00, 0x00, 0x00)),
                PressedBackground: Freeze(Color.FromArgb(0x1A, 0x00, 0x00, 0x00)),
                TabActiveBackground: Freeze(Color.FromArgb(0xD8, 0xFF, 0xFF, 0xFF)),
                TabActiveBorder: Freeze(Color.FromArgb(0x22, 0x00, 0x00, 0x00)),
                PillTrackBackground: Freeze(Color.FromArgb(0x0F, 0x00, 0x00, 0x00)),
                TextPrimary: Freeze(Hex(0x1E2430)),
                TextSecondary: Freeze(Hex(0x475569)),
                TextMuted: Freeze(Hex(0x64748B)),
                ButtonHoverForeground: Freeze(Hex(0x0F172A)),
                ButtonPressedForeground: Freeze(Hex(0x1E293B)),
                ConPtyOnlineBackground: Freeze(Color.FromArgb(0x1C, 0x0F, 0x7B, 0x0F)),
                ConPtyOnlineForeground: Freeze(Hex(0x0F7B0F)),
                ConPtyWarnBackground: Freeze(Color.FromArgb(0x1F, 0xD9, 0x77, 0x06)),
                ConPtyWarnForeground: Freeze(Hex(0xB45309)),
                ConPtyDangerBackground: Freeze(Color.FromArgb(0x1A, 0xC4, 0x2B, 0x1C)),
                ConPtyDangerForeground: Freeze(Hex(0xC42B1C)),
                ConPtyAccentBackground: Freeze(Color.FromArgb(0x1A, 0x00, 0x78, 0xD4)),
                ConPtyAccentForeground: Freeze(Hex(0x005FB8)));
        }

        return new TerminalChromePalette(
            IsLight: false,
            SurfaceBackground: Freeze(palette.Background),
            SurfaceForeground: Freeze(palette.Foreground),
            CaretBrush: Freeze(palette.Caret),
            ChromeBarBackground: Freeze(Color.FromArgb(0x0A, 0xFF, 0xFF, 0xFF)),
            StatusBarBackground: Freeze(Color.FromArgb(0x0D, 0xFF, 0xFF, 0xFF)),
            ChromeBorderBrush: Freeze(Color.FromArgb(0x14, 0xFF, 0xFF, 0xFF)),
            HoverBackground: Freeze(Color.FromArgb(0x18, 0xFF, 0xFF, 0xFF)),
            PressedBackground: Freeze(Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF)),
            TabActiveBackground: Freeze(Color.FromArgb(0x1C, 0xFF, 0xFF, 0xFF)),
            TabActiveBorder: Freeze(Color.FromArgb(0x2A, 0xFF, 0xFF, 0xFF)),
            PillTrackBackground: Freeze(Color.FromArgb(0x12, 0xFF, 0xFF, 0xFF)),
            TextPrimary: Freeze(Hex(0xF1F5F9)),
            TextSecondary: Freeze(Hex(0x94A3B8)),
            TextMuted: Freeze(Hex(0x64748B)),
            ButtonHoverForeground: Freeze(Hex(0xFFFFFF)),
            ButtonPressedForeground: Freeze(Hex(0xE2E8F0)),
            ConPtyOnlineBackground: Freeze(Color.FromArgb(0x26, 0x10, 0xB9, 0x81)),
            ConPtyOnlineForeground: Freeze(Hex(0x34D399)),
            ConPtyWarnBackground: Freeze(Color.FromArgb(0x2B, 0xFC, 0xD3, 0x4D)),
            ConPtyWarnForeground: Freeze(Hex(0xFCD34D)),
            ConPtyDangerBackground: Freeze(Color.FromArgb(0x26, 0xFF, 0x99, 0xA4)),
            ConPtyDangerForeground: Freeze(Hex(0xFF99A4)),
            ConPtyAccentBackground: Freeze(Color.FromArgb(0x26, 0x38, 0xBD, 0xF8)),
            ConPtyAccentForeground: Freeze(Hex(0x38BDF8)));
    }

    public static void ApplyChromeButtonOverrides(ResourceDictionary resources, TerminalChromePalette chrome)
    {
        resources["SubtleFillColorSecondaryBrush"] = chrome.HoverBackground;
        resources["SubtleFillColorTertiaryBrush"] = chrome.PressedBackground;
        resources["ControlFillColorSecondaryBrush"] = chrome.HoverBackground;
        resources["ControlFillColorTertiaryBrush"] = chrome.PressedBackground;
        resources["TextFillColorPrimaryBrush"] = chrome.TextPrimary;
        resources["TextFillColorSecondaryBrush"] = chrome.TextSecondary;
        resources["ButtonForegroundPointerOver"] = chrome.ButtonHoverForeground;
        resources["ButtonForegroundPressed"] = chrome.ButtonPressedForeground;
        resources["ButtonBackgroundPointerOver"] = chrome.HoverBackground;
        resources["ButtonBackgroundPressed"] = chrome.PressedBackground;
    }

    public static void ApplyQuickInputOverrides(ResourceDictionary resources, TerminalChromePalette chrome)
    {
        resources["ControlFillColorDefaultBrush"] = chrome.PillTrackBackground;
        resources["ControlFillColorInputActiveBrush"] = chrome.HoverBackground;
        resources["ControlStrokeColorDefaultBrush"] = Brushes.Transparent;
        resources["ControlStrokeColorSecondaryBrush"] = Brushes.Transparent;
        resources["TextControlBackground"] = chrome.PillTrackBackground;
        resources["TextControlBackgroundPointerOver"] = chrome.HoverBackground;
        resources["TextControlBackgroundFocused"] = chrome.HoverBackground;
        resources["TextControlBorderBrush"] = Brushes.Transparent;
        resources["TextControlBorderBrushPointerOver"] = chrome.ChromeBorderBrush;
        resources["TextControlBorderBrushFocused"] = chrome.TabActiveBorder;
        resources["TextControlForeground"] = chrome.SurfaceForeground;
        resources["TextControlForegroundPointerOver"] = chrome.SurfaceForeground;
        resources["TextControlForegroundFocused"] = chrome.SurfaceForeground;
        resources["TextControlPlaceholderForeground"] = chrome.TextMuted;
        resources["TextControlPlaceholderForegroundPointerOver"] = chrome.TextSecondary;
        resources["TextControlPlaceholderForegroundFocused"] = chrome.TextMuted;
    }

    public static void ApplySurfaceResources(ResourceDictionary resources, TerminalChromePalette chrome)
    {
        resources["TermCanvasBgBrush"] = chrome.SurfaceBackground;
        resources["TermCanvasFgBrush"] = chrome.SurfaceForeground;
        resources["TermCaretBrush"] = chrome.CaretBrush;
        resources["TermChromeBarBgBrush"] = chrome.ChromeBarBackground;
        resources["TermStatusBarBgBrush"] = chrome.StatusBarBackground;
        resources["TermChromeBorderBrush"] = chrome.ChromeBorderBrush;
        resources["TermChromePillBgBrush"] = chrome.PillTrackBackground;
        resources["TermChromePrimaryBrush"] = chrome.TextPrimary;
        resources["TermChromeSecondaryBrush"] = chrome.TextSecondary;
        resources["TermChromeMutedBrush"] = chrome.TextMuted;
        resources["TermConPtyAccentBgBrush"] = chrome.ConPtyAccentBackground;
        resources["TermConPtyAccentFgBrush"] = chrome.ConPtyAccentForeground;
    }

    private static Color Hex(uint rgb) =>
        Color.FromRgb((byte)((rgb >> 16) & 0xFF), (byte)((rgb >> 8) & 0xFF), (byte)(rgb & 0xFF));

    private static SolidColorBrush Freeze(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }
}
