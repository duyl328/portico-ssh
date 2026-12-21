using System.Windows.Media;
using Portico.Windows.Themes;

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
/// Six curated terminal color themes matching Portico macOS SwiftTerm palettes.
/// </summary>
public static class TerminalPalettes
{
    public static readonly IReadOnlyList<TerminalPaletteSpec> All =
    [
        new("auto", "Follow Theme", Hex(0x15171C), Hex(0xE7EBF1), Hex(0x73CCC7), Hex(0x34D399), false),
        new("obsidian", "Obsidian Night", Hex(0x15171C), Hex(0xE7EBF1), Hex(0x73CCC7), Hex(0x34D399), false),
        new("midnight", "Midnight Ink", Hex(0x0B0D12), Hex(0xEDF2F7), Hex(0x7AA2F7), Hex(0x9ECE6A), false),
        new("nord", "Nord Frost", Hex(0x2E3440), Hex(0xECEFF4), Hex(0x88C0D0), Hex(0xA3BE8C), false),
        new("paper_light", "Paper Light", Hex(0xF8F9FB), Hex(0x1E2430), Hex(0x0E7490), Hex(0x059669), true),
        new("solarized_light", "Solarized Sand", Hex(0xFDF6E3), Hex(0x37474F), Hex(0x268BD2), Hex(0x859900), true)
    ];

    public static TerminalPaletteSpec Resolve(string? themeId, AppThemeMode effectiveAppTheme)
    {
        string id = (themeId ?? "auto").Trim().ToLowerInvariant();
        if (id == "auto")
        {
            return effectiveAppTheme == AppThemeMode.Light
                ? All.First(p => p.Id == "paper_light")
                : All.First(p => p.Id == "obsidian");
        }
        return All.FirstOrDefault(p => p.Id == id) ?? All[1];
    }

    private static Color Hex(uint rgb) =>
        Color.FromRgb((byte)((rgb >> 16) & 0xFF), (byte)((rgb >> 8) & 0xFF), (byte)(rgb & 0xFF));
}
