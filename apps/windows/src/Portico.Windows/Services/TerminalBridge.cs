using System.Text;
using System.Text.Json;
using System.Windows.Media;
using Portico.Windows.Themes;

namespace Portico.Windows.Services;

/// <summary>
/// Pure helper for bridging raw ConPTY byte streams with the offline xterm.js WebView2 host.
/// Handles bounded raw VT scrollback replay, base64 framing, and ANSI 16-color theme payloads.
/// </summary>
public static class TerminalBridge
{
    public const int DefaultMaxRawBytes = 256 * 1024;
    public const int DefaultKeepRawBytes = 192 * 1024;

    public static string BuildWriteMessage(byte[] rawBytes)
        => JsonSerializer.Serialize(new { type = "write", data = Convert.ToBase64String(rawBytes) });

    public static string BuildWriteTextMessage(string text)
        => BuildWriteMessage(Encoding.UTF8.GetBytes(text));

    public static string BuildResetAndWriteMessage(byte[] rawBytes)
        => JsonSerializer.Serialize(new { type = "reset_and_write", data = Convert.ToBase64String(rawBytes) });

    public static string BuildClearMessage() => """{"type":"clear"}""";

    public static string BuildFocusMessage() => """{"type":"focus"}""";

    public static string BuildFitMessage() => """{"type":"fit"}""";

    public static string BuildThemeMessage(TerminalPaletteSpec palette, double fontSize)
    {
        var theme = palette.IsLight
            ? new Dictionary<string, string>
            {
                ["background"] = ToHex(palette.Background),
                ["foreground"] = ToHex(palette.Foreground),
                ["cursor"] = ToHex(palette.Caret),
                ["cursorAccent"] = ToHex(palette.Background),
                ["selectionBackground"] = "rgba(14, 116, 144, 0.22)",
                ["black"] = "#1E2430",
                ["red"] = "#C53030",
                ["green"] = "#059669",
                ["yellow"] = "#B7791F",
                ["blue"] = "#2563EB",
                ["magenta"] = "#9333EA",
                ["cyan"] = "#0E7490",
                ["white"] = "#CBD5E1",
                ["brightBlack"] = "#64748B",
                ["brightRed"] = "#DC2626",
                ["brightGreen"] = "#10B981",
                ["brightYellow"] = "#D97706",
                ["brightBlue"] = "#3B82F6",
                ["brightMagenta"] = "#A855F7",
                ["brightCyan"] = "#06B6D4",
                ["brightWhite"] = "#0F172A"
            }
            : new Dictionary<string, string>
            {
                ["background"] = ToHex(palette.Background),
                ["foreground"] = ToHex(palette.Foreground),
                ["cursor"] = ToHex(palette.Caret),
                ["cursorAccent"] = ToHex(palette.Background),
                ["selectionBackground"] = "rgba(115, 204, 199, 0.28)",
                ["black"] = "#1E293B",
                ["red"] = "#F87171",
                ["green"] = "#34D399",
                ["yellow"] = "#FBBF24",
                ["blue"] = "#60A5FA",
                ["magenta"] = "#C084FC",
                ["cyan"] = "#22D3EE",
                ["white"] = "#E2E8F0",
                ["brightBlack"] = "#64748B",
                ["brightRed"] = "#FCA5A5",
                ["brightGreen"] = "#6EE7B7",
                ["brightYellow"] = "#FDE68A",
                ["brightBlue"] = "#93C5FD",
                ["brightMagenta"] = "#D8B4FE",
                ["brightCyan"] = "#67E8F9",
                ["brightWhite"] = "#F8FAFC"
            };

        return JsonSerializer.Serialize(new
        {
            type = "theme",
            fontSize = Math.Clamp(fontSize, 10, 24),
            theme
        });
    }

    public static void AppendBoundedBytes(List<byte> buffer, ReadOnlySpan<byte> chunk, int maxBytes = DefaultMaxRawBytes, int keepBytes = DefaultKeepRawBytes)
    {
        if (chunk.Length == 0) return;
        for (int i = 0; i < chunk.Length; i++)
            buffer.Add(chunk[i]);
        if (buffer.Count > maxBytes)
        {
            int removeCount = buffer.Count - Math.Min(keepBytes, maxBytes);
            if (removeCount > 0)
                buffer.RemoveRange(0, removeCount);
        }
    }

    public static string ToHex(Color c) => $"#{c.R:X2}{c.G:X2}{c.B:X2}";
}
