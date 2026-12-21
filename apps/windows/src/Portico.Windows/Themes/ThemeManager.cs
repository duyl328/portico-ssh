using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using Microsoft.Win32;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;

namespace Portico.Windows.Themes;

public enum AppThemeMode
{
    Light,
    Dark
}

public static class ThemeManager
{
    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaWindowCornerPreference = 33;
    private const int DwmwcpRound = 2;

    private static bool _systemObserverInstalled;

    public static string PreferenceMode { get; private set; } = "system"; // system | light | dark
    public static AppThemeMode Current { get; private set; } = AppThemeMode.Light;
    public static event Action<AppThemeMode>? EffectiveThemeChanged;

    public static AppThemeMode DetectWindowsSystemTheme()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            if (key?.GetValue("AppsUseLightTheme") is int val)
                return val == 1 ? AppThemeMode.Light : AppThemeMode.Dark;
        }
        catch
        {
            // Fallback safely to light.
        }
        return AppThemeMode.Light;
    }

    public static void ApplyPreference(string preferenceMode, Application? app = null)
    {
        PreferenceMode = (preferenceMode ?? "system").Trim().ToLowerInvariant();
        AppThemeMode resolved = PreferenceMode switch
        {
            "light" => AppThemeMode.Light,
            "dark" => AppThemeMode.Dark,
            _ => DetectWindowsSystemTheme()
        };
        Apply(resolved, app);
        EnsureSystemObserver(app);
    }

    public static void Apply(AppThemeMode mode, Application? app = null)
    {
        Current = mode;
        var targetApp = app ?? Application.Current;
        if (targetApp is null)
            return;

        try
        {
            var wpfUiTheme = mode == AppThemeMode.Dark ? ApplicationTheme.Dark : ApplicationTheme.Light;
            foreach (var dict in targetApp.Resources.MergedDictionaries)
            {
                if (dict is Wpf.Ui.Markup.ThemesDictionary td)
                    td.Theme = wpfUiTheme;
            }
            ApplicationThemeManager.Apply(wpfUiTheme, WindowBackdropType.None, updateAccent: false);
        }
        catch
        {
            // Safe fallback during offscreen rendering.
        }

        string themeUri = mode == AppThemeMode.Dark
            ? "Themes/DarkTheme.xaml"
            : "Themes/LightTheme.xaml";

        var merged = targetApp.Resources.MergedDictionaries;
        var existingTheme = merged.FirstOrDefault(d =>
            d.Source is not null &&
            (d.Source.OriginalString.EndsWith("LightTheme.xaml", StringComparison.OrdinalIgnoreCase)
             || d.Source.OriginalString.EndsWith("DarkTheme.xaml", StringComparison.OrdinalIgnoreCase)));

        var newDict = new ResourceDictionary { Source = new Uri(themeUri, UriKind.Relative) };
        if (existingTheme is not null)
        {
            int idx = merged.IndexOf(existingTheme);
            merged[idx] = newDict;
        }
        else
        {
            merged.Add(newDict);
        }

        foreach (Window win in targetApp.Windows)
        {
            ApplyWindowChrome(win, mode);
        }
        EffectiveThemeChanged?.Invoke(mode);
    }

    public static void ApplyWindowChrome(Window window, AppThemeMode mode)
    {
        try
        {
            IntPtr hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero)
                return;
            int dark = mode == AppThemeMode.Dark ? 1 : 0;
            DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref dark, sizeof(int));

            int corners = DwmwcpRound;
            DwmSetWindowAttribute(hwnd, DwmwaWindowCornerPreference, ref corners, sizeof(int));
        }
        catch
        {
            // Ignore on older Windows builds or offscreen render targets.
        }
    }

    private static void EnsureSystemObserver(Application? app)
    {
        if (_systemObserverInstalled)
            return;
        _systemObserverInstalled = true;
        SystemEvents.UserPreferenceChanged += (_, args) =>
        {
            if (args.Category == UserPreferenceCategory.General && PreferenceMode == "system")
            {
                var targetApp = app ?? Application.Current;
                targetApp?.Dispatcher.Invoke(() => Apply(DetectWindowsSystemTheme(), targetApp));
            }
        };
    }

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);
}
