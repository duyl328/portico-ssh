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

    /// <summary>
    /// Native Windows 11 Mica Alt backdrop used across Portico FluentWindow shells.
    /// </summary>
    public const WindowBackdropType DefaultBackdrop = WindowBackdropType.Tabbed;

    /// <summary>
    /// Official WPF-UI 4.3.0 surface/elevation/typography keys that Portico theme dictionaries
    /// MUST NEVER override with opaque flat colors.
    /// </summary>
    public static readonly IReadOnlyList<string> ProtectedWpfUiResourceKeys =
    [
        "ApplicationBackgroundBrush",
        "SolidBackgroundFillColorBaseBrush",
        "LayerFillColorDefaultBrush",
        "CardBackgroundFillColorDefaultBrush",
        "CardStrokeColorDefaultBrush",
        "CardBorderBrush",
        "ControlElevationBorderBrush",
        "DividerStrokeColorDefaultBrush",
        "SubtleFillColorSecondaryBrush",
        "SubtleFillColorTertiaryBrush",
        "TextFillColorPrimaryBrush",
        "TextFillColorSecondaryBrush",
        "TextFillColorTertiaryBrush",
        "NavigationViewContentBackground",
        "NavigationViewContentGridBorderBrush",
        "NavigationViewItemBackgroundSelected",
        "NavigationViewItemBackgroundPointerOver",
        "NavigationViewItemBackgroundPressed",
        "NavigationViewSelectionIndicatorForeground",
        "NavigationViewItemSeparatorForeground",
        "NavigationViewItemForeground",
        "NavigationViewItemForegroundPointerOver"
    ];

    private static bool _systemObserverInstalled;
    private static Application? _observedApp;
    private static readonly HashSet<int> DpiHookedWindows = new();

    public static string PreferenceMode { get; private set; } = "system"; // system | light | dark
    public static AppThemeMode Current { get; private set; } = AppThemeMode.Light;
    public static event Action<AppThemeMode>? EffectiveThemeChanged;

    public static string NormalizePreferenceMode(string? preferenceMode)
    {
        return (preferenceMode ?? "system").Trim().ToLowerInvariant() switch
        {
            "light" => "light",
            "dark" => "dark",
            _ => "system"
        };
    }

    public static AppThemeMode ResolveEffectiveTheme(string? preferenceMode, Func<AppThemeMode>? systemThemeProvider = null)
    {
        return NormalizePreferenceMode(preferenceMode) switch
        {
            "light" => AppThemeMode.Light,
            "dark" => AppThemeMode.Dark,
            _ => (systemThemeProvider ?? DetectWindowsSystemTheme)()
        };
    }

    public static ApplicationTheme ToWpfUiTheme(AppThemeMode mode)
        => mode == AppThemeMode.Dark ? ApplicationTheme.Dark : ApplicationTheme.Light;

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
            // Fallback safely to light on restricted environments or non-Windows hosts.
        }
        return AppThemeMode.Light;
    }

    public static void ApplyPreference(string preferenceMode, Application? app = null)
    {
        PreferenceMode = NormalizePreferenceMode(preferenceMode);
        if (app is not null)
            _observedApp = app;

        var resolved = ResolveEffectiveTheme(PreferenceMode);
        Apply(resolved, app);
        EnsureSystemObserver(app);
    }

    public static void Apply(AppThemeMode mode, Application? app = null)
    {
        Current = mode;
        var targetApp = app ?? Application.Current;
        if (targetApp is null)
            return;

        _observedApp = targetApp;
        var wpfUiTheme = ToWpfUiTheme(mode);

        try
        {
            // Activate WPF-UI 4.3.0 native Fluent 2 theme + Windows 11 Mica Alt (Tabbed) backdrop.
            // Keep updateAccent=false so the official Win11 Fluent 2 blue accent stays deterministic
            // across machines and matches the locked design system.
            ApplicationThemeManager.Apply(wpfUiTheme, DefaultBackdrop, updateAccent: false);

            SyncWpfUiThemesDictionary(targetApp, wpfUiTheme, force: false);
        }
        catch
        {
            // Safe fallback during headless / offscreen rendering.
            try
            {
                SyncWpfUiThemesDictionary(targetApp, wpfUiTheme, force: true);
            }
            catch
            {
                // Ignore if resources cannot be mutated in headless test harnesses.
            }
        }

        SwapSemanticThemeDictionary(targetApp, mode);

        foreach (Window win in targetApp.Windows)
        {
            ApplyWindowChrome(win, mode);
        }
        EffectiveThemeChanged?.Invoke(mode);
    }

    public static Brush? ResolvePrimaryTextBrush(Application? app = null)
    {
        var target = app ?? Application.Current;
        if (target is null)
            return null;

        return target.TryFindResource("TextFillColorPrimaryBrush") as Brush
            ?? target.TryFindResource("TextPrimaryBrush") as Brush;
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

    public static void ApplyWindowChrome(Window window, AppThemeMode mode, WindowBackdropType? backdropOverride = null)
    {
        ApplyDpiAwareRendering(window, mode);

        try
        {
            var wpfUiTheme = ToWpfUiTheme(mode);
            var backdrop = backdropOverride ?? DefaultBackdrop;
            var fg = ResolvePrimaryTextBrush(Application.Current);
            if (fg is not null)
                window.Foreground = fg;

            ApplicationThemeManager.Apply(window);

            if (WindowBackdrop.IsSupported(backdrop))
            {
                WindowBackgroundManager.UpdateBackground(window, wpfUiTheme, backdrop);
            }

            SyncTitleBarsInTree(window, mode, fg);
        }
        catch
        {
            // Ignore in headless renderers or when window HWND is not yet created.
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
        var wpfUiTheme = ToWpfUiTheme(mode);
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
                // to full TitleBar height so their glyphs share the exact vertical centerline with TrailingContent.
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

    private static void SyncWpfUiThemesDictionary(Application targetApp, ApplicationTheme wpfUiTheme, bool force)
    {
        if (!force && ApplicationThemeManager.GetAppTheme() == wpfUiTheme)
            return;

        var appDicts = targetApp.Resources.MergedDictionaries;
        for (int i = 0; i < appDicts.Count; i++)
        {
            if (appDicts[i] is Wpf.Ui.Markup.ThemesDictionary)
            {
                appDicts[i] = new Wpf.Ui.Markup.ThemesDictionary { Theme = wpfUiTheme };
                return;
            }
        }
    }

    private static void SwapSemanticThemeDictionary(Application targetApp, AppThemeMode mode)
    {
        string themeUri = mode == AppThemeMode.Dark
            ? "pack://application:,,,/Portico;component/Themes/DarkTheme.xaml"
            : "pack://application:,,,/Portico;component/Themes/LightTheme.xaml";

        var merged = targetApp.Resources.MergedDictionaries;
        int existingIdx = -1;
        int commonStylesIdx = -1;
        for (int i = 0; i < merged.Count; i++)
        {
            string? src = merged[i].Source?.OriginalString;
            if (src is null)
                continue;

            if (existingIdx < 0 &&
                (src.EndsWith("LightTheme.xaml", StringComparison.OrdinalIgnoreCase)
                 || src.EndsWith("DarkTheme.xaml", StringComparison.OrdinalIgnoreCase)))
            {
                existingIdx = i;
            }
            else if (commonStylesIdx < 0 &&
                     src.EndsWith("CommonStyles.xaml", StringComparison.OrdinalIgnoreCase))
            {
                commonStylesIdx = i;
            }
        }

        var newDict = new ResourceDictionary { Source = new Uri(themeUri, UriKind.Absolute) };
        if (existingIdx >= 0)
        {
            merged[existingIdx] = newDict;
        }
        else if (commonStylesIdx >= 0)
        {
            merged.Insert(commonStylesIdx, newDict);
        }
        else
        {
            merged.Add(newDict);
        }
    }

    private static void EnsureSystemObserver(Application? app)
    {
        if (app is not null)
            _observedApp = app;

        if (_systemObserverInstalled)
            return;

        _systemObserverInstalled = true;
        SystemEvents.UserPreferenceChanged += (_, args) =>
        {
            if (args.Category != UserPreferenceCategory.General || PreferenceMode != "system")
                return;

            var targetApp = _observedApp ?? Application.Current;
            if (targetApp is null || targetApp.Dispatcher.HasShutdownStarted)
                return;

            targetApp.Dispatcher.BeginInvoke(() =>
            {
                if (PreferenceMode != "system")
                    return;

                var detected = DetectWindowsSystemTheme();
                if (detected != Current)
                    Apply(detected, targetApp);
            });
        };
    }
}
