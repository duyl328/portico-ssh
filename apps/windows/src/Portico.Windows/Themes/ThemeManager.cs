using System.Windows;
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
            // Drive WPF-UI base control styles & dark/light caption chrome natively, using None backdrop
            // so our cool-tone luminous #F3F6FA (Light) / #141820 (Dark) palette renders cleanly without muddy gray tint.
            ApplicationThemeManager.Apply(wpfUiTheme, WindowBackdropType.None, updateAccent: false);

            if (ApplicationThemeManager.GetAppTheme() != wpfUiTheme)
            {
                var appDicts = targetApp.Resources.MergedDictionaries;
                for (int i = 0; i < appDicts.Count; i++)
                {
                    if (appDicts[i] is Wpf.Ui.Markup.ThemesDictionary)
                        appDicts[i] = new Wpf.Ui.Markup.ThemesDictionary { Theme = wpfUiTheme };
                }
            }
        }
        catch
        {
            // Safe fallback during offscreen rendering.
        }

        string themeUri = mode == AppThemeMode.Dark
            ? "pack://application:,,,/Portico;component/Themes/DarkTheme.xaml"
            : "pack://application:,,,/Portico;component/Themes/LightTheme.xaml";

        var merged = targetApp.Resources.MergedDictionaries;
        var existingTheme = merged.FirstOrDefault(d =>
            d.Source is not null &&
            (d.Source.OriginalString.EndsWith("LightTheme.xaml", StringComparison.OrdinalIgnoreCase)
             || d.Source.OriginalString.EndsWith("DarkTheme.xaml", StringComparison.OrdinalIgnoreCase)));

        var newDict = new ResourceDictionary { Source = new Uri(themeUri, UriKind.Absolute) };
        if (existingTheme is not null)
        {
            // Re-append at the end so our cool-tone Fluent 2 tokens always override ThemesDictionary defaults.
            merged.Remove(existingTheme);
        }
        merged.Add(newDict);

        foreach (Window win in targetApp.Windows)
        {
            ApplyWindowChrome(win, mode);
        }
        EffectiveThemeChanged?.Invoke(mode);
    }

    public static TextFormattingMode ResolveTextFormattingMode(double dpiScale)
        => dpiScale <= LowPpiScaleThreshold + 0.001
            ? TextFormattingMode.Display
            : TextFormattingMode.Ideal;

    public static void ApplyDpiAwareRendering(Window window, AppThemeMode? themeOverride = null, DpiScale? dpiOverride = null)
    {
        var dpi = dpiOverride ?? VisualTreeHelper.GetDpi(window);
        double scale = Math.Max(1.0, dpi.DpiScaleX);

        window.UseLayoutRounding = true;
        window.SnapsToDevicePixels = true;
        TextOptions.SetTextRenderingMode(window, TextRenderingMode.ClearType);
        TextOptions.SetTextFormattingMode(window, ResolveTextFormattingMode(scale));
        RenderOptions.SetClearTypeHint(window, ClearTypeHint.Enabled);
    }

    public static void ApplyWindowChrome(Window window, AppThemeMode mode)
    {
        ApplyDpiAwareRendering(window, mode);

        try
        {
            if (Application.Current?.TryFindResource("TextPrimaryBrush") is Brush fg)
                window.Foreground = fg;
            ApplicationThemeManager.Apply(window);
            SyncTitleBarsInTree(window, mode, Application.Current?.TryFindResource("TextPrimaryBrush") as Brush);
        }
        catch
        {
            // Ignore in headless renderers.
        }

        int key = window.GetHashCode();
        if (DpiHookedWindows.Add(key))
        {
            window.DpiChanged += (_, args) => ApplyDpiAwareRendering(window, Current, args.NewDpi);
            window.Closed += (_, _) => DpiHookedWindows.Remove(key);
        }
    }

    public static void SyncTitleBarsInTree(DependencyObject root, AppThemeMode mode, Brush? fgBrush)
    {
        var wpfUiTheme = mode == AppThemeMode.Dark ? ApplicationTheme.Dark : ApplicationTheme.Light;
        var queue = new Queue<DependencyObject>();
        queue.Enqueue(root);
        while (queue.Count > 0)
        {
            var cur = queue.Dequeue();
            if (cur is TitleBar tb)
            {
                tb.ApplicationTheme = wpfUiTheme;
                if (fgBrush is not null)
                    tb.ButtonsForeground = fgBrush;
            }
            else if (cur is TitleBarButton tbb)
            {
                if (fgBrush is not null)
                {
                    tbb.ButtonsForeground = fgBrush;
                    tbb.SetValue(TitleBarButton.RenderButtonsForegroundProperty, fgBrush);
                }
                // Stretch caption buttons (Minimize/Maximize/Close) and their immediate container chain
                // to full TitleBar height so their glyphs share the exact vertical centerline with TrailingContent (🌙 ↻ +).
                tbb.Height = double.NaN;
                tbb.VerticalAlignment = VerticalAlignment.Stretch;
                for (DependencyObject? p = VisualTreeHelper.GetParent(tbb); p is not null and not TitleBar; p = VisualTreeHelper.GetParent(p))
                {
                    if (p is FrameworkElement fe)
                    {
                        fe.VerticalAlignment = VerticalAlignment.Stretch;
                        if (fe is System.Windows.Controls.StackPanel)
                            fe.Height = double.NaN;
                    }
                }
            }
            int count = VisualTreeHelper.GetChildrenCount(cur);
            for (int i = 0; i < count; i++)
                queue.Enqueue(VisualTreeHelper.GetChild(cur, i));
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
}
