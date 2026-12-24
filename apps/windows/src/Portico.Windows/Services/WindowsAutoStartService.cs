using System.Security;
using Microsoft.Win32;

namespace Portico.Windows.Services;

public sealed record AutoStartState(bool Enabled, bool SilentBackground, string? CommandLine);

public sealed record AutoStartApplyResult(bool Success, string? CommandLine, string? ErrorMessage = null);

/// <summary>
/// Manages per-user Windows logon auto-start via <c>HKCU\Software\Microsoft\Windows\CurrentVersion\Run</c>
/// without requiring UAC elevation. Default is OFF and only written on explicit user opt-in.
/// </summary>
public static class WindowsAutoStartService
{
    public const string DefaultRunSubKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    public const string DefaultValueName = "Portico";
    public const string SilentBackgroundFlag = "--background";

    public static string BuildLaunchCommand(string executablePath, bool silentTrayMode)
    {
        string trimmed = (executablePath ?? string.Empty).Trim().Trim('"');
        if (string.IsNullOrWhiteSpace(trimmed))
            throw new ArgumentException("Executable path cannot be empty.", nameof(executablePath));

        return silentTrayMode
            ? $"\"{trimmed}\" {SilentBackgroundFlag}"
            : $"\"{trimmed}\"";
    }

    public static AutoStartState Query(string? subKeyPath = null, string? valueName = null)
    {
        if (!OperatingSystem.IsWindows())
            return new AutoStartState(false, false, null);

        string keyPath = string.IsNullOrWhiteSpace(subKeyPath) ? DefaultRunSubKeyPath : subKeyPath;
        string name = string.IsNullOrWhiteSpace(valueName) ? DefaultValueName : valueName;

        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(keyPath, writable: false);
            string? raw = key?.GetValue(name) as string;
            if (string.IsNullOrWhiteSpace(raw))
                return new AutoStartState(false, false, null);

            bool silent = raw.Contains(SilentBackgroundFlag, StringComparison.OrdinalIgnoreCase)
                          || raw.Contains("--agent-only", StringComparison.OrdinalIgnoreCase);
            return new AutoStartState(true, silent, raw);
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return new AutoStartState(false, false, null);
        }
    }

    public static AutoStartApplyResult Apply(
        bool launchAtLogin,
        bool silentTrayMode,
        string? executablePath = null,
        string? subKeyPath = null,
        string? valueName = null)
    {
        if (!OperatingSystem.IsWindows())
            return new AutoStartApplyResult(false, null, "当前运行环境不支持 Windows 注册表自启配置");

        string keyPath = string.IsNullOrWhiteSpace(subKeyPath) ? DefaultRunSubKeyPath : subKeyPath;
        string name = string.IsNullOrWhiteSpace(valueName) ? DefaultValueName : valueName;

        try
        {
            if (launchAtLogin)
            {
                string exe = string.IsNullOrWhiteSpace(executablePath)
                    ? Environment.ProcessPath ?? string.Empty
                    : executablePath;
                if (string.IsNullOrWhiteSpace(exe))
                    return new AutoStartApplyResult(false, null, "无法解析当前可执行文件路径");

                string cmd = BuildLaunchCommand(exe, silentTrayMode);
                using RegistryKey? key = Registry.CurrentUser.CreateSubKey(keyPath, writable: true);
                if (key is null)
                    return new AutoStartApplyResult(false, null, "无法打开当前用户 Run 注册表项");

                key.SetValue(name, cmd, RegistryValueKind.String);
                return new AutoStartApplyResult(true, cmd);
            }

            using RegistryKey? existing = Registry.CurrentUser.OpenSubKey(keyPath, writable: true);
            existing?.DeleteValue(name, throwOnMissingValue: false);
            return new AutoStartApplyResult(true, null);
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or PlatformNotSupportedException or ArgumentException)
        {
            return new AutoStartApplyResult(false, null, ex.Message);
        }
    }
}
