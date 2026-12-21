using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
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
    public const double LowPpiScaleThreshold = 1.25;

    private static bool _systemObserverInstalled;
    private static readonly HashSet<int> DpiHookedWindows = new();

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

    /// <summary>
    /// On low/standard-PPI displays (&lt;= 125% / 120 DPI, e.g. 27" 1440p/1080p monitors),
    /// WPF Display formatting snaps 11–14px glyph stems to the physical pixel grid, eliminating
    /// subpixel smear. On high-PPI displays (&gt; 125%, e.g. 16" 2560x1600 @ 150–175%), Ideal
    /// formatting preserves crisp proportional kerning alongside ClearType subpixel AA.
    /// </summary>
    public static TextFormattingMode ResolveTextFormattingMode(double dpiScale)
        => dpiScale <= LowPpiScaleThreshold + 0.001
            ? TextFormattingMode.Display
            : TextFormattingMode.Ideal;

    public static void ApplyDpiAwareRendering(Window window, AppThemeMode? themeOverride = null, DpiScale? dpiOverride = null)
    {
        var dpi = dpiOverride ?? VisualTreeHelper.GetDpi(window);
        double scale = Math.Max(1.0, dpi.DpiScaleX);
        bool isLowPpi = scale <= LowPpiScaleThreshold + 0.001;
        var mode = themeOverride ?? Current;

        window.UseLayoutRounding = true;
        window.SnapsToDevicePixels = true;
        TextOptions.SetTextRenderingMode(window, TextRenderingMode.ClearType);
        TextOptions.SetTextFormattingMode(window, ResolveTextFormattingMode(scale));
        RenderOptions.SetClearTypeHint(window, ClearTypeHint.Enabled);

        // Low-PPI display (<= 1.25x) contrast compensation: deepen secondary & muted text
        // so 12px labels never wash out after ClearType edge blending on 96–120 DPI panels.
        if (isLowPpi)
        {
            var secBrush = new SolidColorBrush(mode == AppThemeMode.Dark
                ? Color.FromRgb(0xC2, 0xCA, 0xD6)
                : Color.FromRgb(0x3B, 0x44, 0x54));
            var mutedBrush = new SolidColorBrush(mode == AppThemeMode.Dark
                ? Color.FromRgb(0x9C, 0xA6, 0xB8)
                : Color.FromRgb(0x52, 0x5E, 0x70));
            secBrush.Freeze();
            mutedBrush.Freeze();
            window.Resources["TextSecondaryBrush"] = secBrush;
            window.Resources["TextMutedBrush"] = mutedBrush;
        }
        else
        {
            window.Resources.Remove("TextSecondaryBrush");
            window.Resources.Remove("TextMutedBrush");
        }
    }

    public static void ApplyWindowChrome(Window window, AppThemeMode mode)
    {
        ApplyDpiAwareRendering(window, mode);

        int key = window.GetHashCode();
        if (DpiHookedWindows.Add(key))
        {
            window.DpiChanged += (_, args) => ApplyDpiAwareRendering(window, Current, args.NewDpi);
            window.Closed += (_, _) => DpiHookedWindows.Remove(key);
        }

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
