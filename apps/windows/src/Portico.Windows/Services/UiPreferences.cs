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
    [JsonPropertyName("terminal_scrollback_lines")] public int TerminalScrollbackLines { get; set; } = 6000;
    [JsonPropertyName("external_terminal")] public string ExternalTerminal { get; set; } = "auto"; // auto | windows_terminal | wezterm | alacritty | cmd
    [JsonPropertyName("sidebar_width")] public double SidebarWidth { get; set; } = 216.0;
    [JsonPropertyName("sidebar_open")] public bool SidebarOpen { get; set; } = true;
    [JsonPropertyName("fleet_layout")] public string FleetLayout { get; set; } = "grid"; // grid | list
    [JsonPropertyName("global_hotkey_enabled")] public bool GlobalHotkeyEnabled { get; set; } = true;
    [JsonPropertyName("global_hotkey_preset")] public string GlobalHotkeyPreset { get; set; } = "Ctrl+Alt+P";
    [JsonPropertyName("auto_reconnect_on_wake")] public bool AutoReconnectOnWake { get; set; } = true;
    [JsonPropertyName("launch_at_login")] public bool LaunchAtLogin { get; set; } = false;
    [JsonPropertyName("silent_tray_mode")] public bool SilentTrayMode { get; set; } = false;
    [JsonPropertyName("persistent_terminal_tmux")] public bool PersistentTerminalTmux { get; set; } = false;
    [JsonPropertyName("tmux_idle_ttl_mins")] public int TmuxIdleTtlMins { get; set; } = 480;
    [JsonPropertyName("minimize_to_tray_on_close")] public bool MinimizeToTrayOnClose { get; set; } = true;
    [JsonPropertyName("confirm_close_running_terminal")] public bool ConfirmCloseRunningTerminal { get; set; } = true;
    [JsonPropertyName("ai_approval_popup_enabled")] public bool AiApprovalPopupEnabled { get; set; } = true;
    [JsonPropertyName("auto_refresh_enabled")] public bool AutoRefreshEnabled { get; set; } = true;
    [JsonPropertyName("detail_refresh_seconds")] public int DetailRefreshSeconds { get; set; } = 4;
    [JsonPropertyName("overview_refresh_seconds")] public int OverviewRefreshSeconds { get; set; } = 15;
    [JsonPropertyName("container_refresh_seconds")] public int ContainerRefreshSeconds { get; set; } = 12;
    [JsonPropertyName("offline_backoff_seconds")] public int OfflineBackoffSeconds { get; set; } = 60;
    [JsonPropertyName("disk_warn_threshold")] public int DiskWarnThreshold { get; set; } = 80;
    [JsonPropertyName("load_warn_threshold")] public int LoadWarnThreshold { get; set; } = 70;
    [JsonPropertyName("sftp_missing_policy")] public string SftpMissingPolicy { get; set; } = "ask"; // ask | auto | fallback
    [JsonPropertyName("detail_services_split_open")] public bool DetailServicesSplitOpen { get; set; } = true;
    [JsonPropertyName("detail_left_width")] public double DetailLeftWidth { get; set; } = 390.0;
    [JsonPropertyName("detail_terminal_width")] public double DetailTerminalWidth { get; set; } = 520.0;
    [JsonPropertyName("detail_terminal_height")] public double DetailTerminalHeight { get; set; } = 270.0;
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
