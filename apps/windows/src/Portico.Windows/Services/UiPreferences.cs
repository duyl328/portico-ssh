using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using Portico.Windows.Models;

namespace Portico.Windows.Services;

public sealed class UiPreferences
{
    [JsonPropertyName("appearance")] public string Appearance { get; set; } = "system"; // system | light | dark
    [JsonPropertyName("terminal_theme")] public string TerminalTheme { get; set; } = "auto";
    [JsonPropertyName("terminal_font_size")] public double TerminalFontSize { get; set; } = 13.0;
    [JsonPropertyName("sidebar_width")] public double SidebarWidth { get; set; } = 216.0;
    [JsonPropertyName("sidebar_open")] public bool SidebarOpen { get; set; } = true;
    [JsonPropertyName("fleet_layout")] public string FleetLayout { get; set; } = "grid"; // grid | list
    [JsonPropertyName("global_hotkey_enabled")] public bool GlobalHotkeyEnabled { get; set; } = true;
    [JsonPropertyName("global_hotkey_preset")] public string GlobalHotkeyPreset { get; set; } = "Ctrl+Alt+P";
    [JsonPropertyName("auto_reconnect_on_wake")] public bool AutoReconnectOnWake { get; set; } = true;
}

public static class UiPreferencesStore
{
    public static string GetFilePath(string dataDir) => Path.Combine(dataDir, "windows-ui-prefs.json");

    public static UiPreferences Load(string dataDir)
    {
        try
        {
            string path = GetFilePath(dataDir);
            if (!File.Exists(path))
                return new UiPreferences();
            string raw = File.ReadAllText(path);
            return JsonSerializer.Deserialize<UiPreferences>(raw, PorticoJson.Options) ?? new UiPreferences();
        }
        catch
        {
            return new UiPreferences();
        }
    }

    public static void Save(string dataDir, UiPreferences prefs)
    {
        try
        {
            Directory.CreateDirectory(dataDir);
            string path = GetFilePath(dataDir);
            string json = JsonSerializer.Serialize(prefs, new JsonSerializerOptions { WriteIndented = true });
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, json);
            File.Move(tmp, path, overwrite: true);
        }
        catch
        {
            // Never crash UI on preference save error.
        }
    }
}
