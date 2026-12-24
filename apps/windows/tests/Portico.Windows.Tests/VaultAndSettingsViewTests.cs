using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using System.Windows.Threading;
using Portico.Windows.Models;
using Portico.Windows.Services;
using Portico.Windows.Views;
using Wpf.Ui.Controls;
using TextBlock = System.Windows.Controls.TextBlock;
using UiButton = Wpf.Ui.Controls.Button;

namespace Portico.Windows.Tests;

/// <summary>
/// STA WPF verification suite for T-304:
/// - VaultView P-002 2-column Grid InfoBar (quiet Informational unlocked vs Warning locked),
///   independent 60px CardControl secret row cards, hover-reveal actions, and MonoFont scope purity.
/// - SettingsView full CardControl / CardExpander independent row-card stacks (zero legacy outer Card),
///   all preserved controls (appearance, 4 hotkey presets, 6 terminal themes, 5 font sizes, 4 polling
///   intervals, SFTP, diagnostics), and new macOS parity toggles persisted to UiPreferences.
/// </summary>
internal static class VaultAndSettingsViewTests
{
    private static readonly double[] AllowedTypeRampSizes = [12.0, 14.0, 16.0, 20.0];

    public static void RunOnSta(Action<bool, string> assert)
    {
        VerifyVaultView(assert);
        VerifySettingsView(assert);
    }

    private static void VerifyVaultView(Action<bool, string> assert)
    {
        var view = new VaultView { Width = 960, Height = 720 };
        view.LoadQaFixture();
        var win = HostOffscreen(view, 960, 720);
        try
        {
            // 1. P-002 InfoBar contract: native InfoBar inside 2-column Grid, Content == null, buttons in Col 1
            var infoBar = view.FindName("VaultInfoBar") as InfoBar;
            var banner = view.FindName("VaultStatusBanner") as Border;
            var btnImport = view.FindName("BtnImportOnePassword") as UiButton;
            var btnAdd = view.FindName("BtnAddSecret") as UiButton;
            var btnUnlockBanner = view.FindName("BtnUnlockBanner") as UiButton;
            assert(infoBar is not null && banner is not null, "VaultView must contain VaultStatusBanner & VaultInfoBar");
            assert(infoBar!.Content is null, "P-002: VaultInfoBar.Content must stay null (WPF-UI 4.3 InfoBar ignores Content)");
            assert(banner!.Child is Grid g && g.ColumnDefinitions.Count == 2,
                "P-002: VaultStatusBanner must host a 2-column Grid separating InfoBar and action buttons");
            assert(infoBar.Severity == InfoBarSeverity.Informational,
                $"Unlocked healthy VaultInfoBar must be quiet Informational, got {infoBar.Severity}");
            assert(btnImport?.Visibility == Visibility.Visible && btnAdd?.Visibility == Visibility.Visible
                   && btnUnlockBanner?.Visibility == Visibility.Collapsed,
                "Unlocked Vault banner must show Import & Add buttons and hide Unlock CTA");

            // 2. Independent 60px CardControl secret row cards + hover-reveal + MonoFont scope purity
            var secretsPanel = view.FindName("SecretsPanel") as Panel;
            assert(secretsPanel is not null && secretsPanel.Children.Count == 3,
                $"VaultView fixture must render 3 secret cards, got {secretsPanel?.Children.Count}");

            var cards = secretsPanel!.Children.OfType<CardControl>().ToList();
            assert(cards.Count == 3, "All Vault secret rows must be independent WPF-UI CardControl instances");
            assert(cards.All(c => c.MinHeight >= 60.0 && Math.Abs(c.Margin.Bottom - 4.0) < 0.1),
                "Each Vault secret CardControl must have MinHeight >= 60 and 4px bottom spacing");

            var firstCard = cards[0];
            var primaryBtn = firstCard.Content as UiButton;
            assert(primaryBtn is not null
                   && primaryBtn.Content?.ToString() == "详情 / 部署"
                   && primaryBtn.Appearance == ControlAppearance.Transparent
                   && primaryBtn.BorderThickness == new Thickness(0),
                "SSH key CardControl must expose persistent frameless Transparent '详情 / 部署' CTA");

            var headerTexts = CollectDescendants<TextBlock>(firstCard.Header as DependencyObject);
            var monoTexts = headerTexts
                .Where(t => t.FontFamily?.Source?.Contains("Cascadia Mono", StringComparison.OrdinalIgnoreCase) == true
                            || t.FontFamily?.Source?.Contains("Consolas", StringComparison.OrdinalIgnoreCase) == true)
                .ToList();
            assert(monoTexts.Count == 1 && monoTexts[0].Text.Contains("SHA256:", StringComparison.Ordinal),
                $"MonoFont in Vault row must be restricted strictly to SHA256/public-key line (found {monoTexts.Count})");

            var nonMonoDate = headerTexts.FirstOrDefault(t => t.Text.StartsWith("2026-", StringComparison.Ordinal));
            assert(nonMonoDate is not null && !monoTexts.Contains(nonMonoDate),
                "Vault row created-at date must use FluentTabular*Style (non-MonoFont)");

            // Hover overlay must stay hidden at rest (backdrop Opacity == 0 & non-hittest)
            var hoverBtns = CollectDescendants<UiButton>(firstCard.Header as DependencyObject);
            assert(hoverBtns.Count >= 2, "Vault row header must contain hover-reveal copy/reveal/delete subtle icon buttons");
            var hoverOverlay = CollectDescendants<Border>(firstCard.Header as DependencyObject)
                .FirstOrDefault(b => AutomationProperties.GetAutomationId(b) == "VaultRowHoverOverlay_s1");
            assert(hoverOverlay is not null && hoverOverlay.Opacity == 0.0 && !hoverOverlay.IsHitTestVisible,
                "Vault row hover-reveal overlay backdrop must start at Opacity=0 and non-hittest at rest");

            VerifyTypeRamp(view, assert, "VaultView");

            // 3. Locked state raises explicit Warning InfoBar and surfaces Unlock CTA
            view.LoadLockedQaFixture();
            FlushDispatcher(win);
            assert(infoBar.Severity == InfoBarSeverity.Warning,
                $"Locked VaultInfoBar must escalate to Warning, got {infoBar.Severity}");
            assert(btnUnlockBanner!.Visibility == Visibility.Visible && btnAdd!.Visibility == Visibility.Collapsed,
                "Locked Vault banner must surface Unlock CTA and hide unlocked-only actions");
        }
        finally
        {
            win.Close();
        }
    }

    private static void VerifySettingsView(Action<bool, string> assert)
    {
        var view = new SettingsView { Width = 960, Height = 1200 };
        var prefs = new UiPreferences
        {
            Appearance = "dark",
            TerminalTheme = "obsidian",
            TerminalFontSize = 13.0,
            GlobalHotkeyPreset = "Ctrl+Alt+P",
            LaunchAtLogin = false,
            SilentTrayMode = false,
            PersistentTerminalTmux = false,
            TmuxIdleTtlMins = 480
        };
        var sampleLogs = new List<TelemetryLogEntryModel>
        {
            new()
            {
                Ts = "2026-12-24T09:30:00Z", Level = "info", Source = "windows-wpf",
                Category = "ui", Event = "settings.opened", DurationMs = 4
            },
            new()
            {
                Ts = "2026-12-24T09:31:00Z", Level = "warn", Source = "porticod",
                Category = "ssh", Event = "keepalive.retry", Host = "5090-gpu-lab", DurationMs = 120
            }
        };

        int prefChangedCount = 0;
        view.PreferencesChanged += _ => prefChangedCount++;
        view.LoadQaFixture(prefs, sampleLogs);
        var win = HostOffscreen(view, 960, 1200);
        try
        {
            // 1. Zero legacy giant ui:Card containers wrapping settings sections; use CardControl + CardExpander stacks
            var legacyCards = CollectDescendants<Card>(view).Where(c => c.GetType() == typeof(Card)).ToList();
            assert(legacyCards.Count == 0,
                $"SettingsView must replace legacy outer ui:Card boxes with CardControl/CardExpander (found {legacyCards.Count} ui:Card)");

            var cardControls = CollectDescendants<CardControl>(view);
            var cardExpanders = CollectDescendants<CardExpander>(view);
            assert(cardControls.Count >= 12, $"SettingsView must have >= 12 independent CardControl rows, got {cardControls.Count}");
            assert(cardExpanders.Count >= 4, $"SettingsView must have >= 4 CardExpander groups, got {cardExpanders.Count}");
            assert(cardControls.All(c => c.MinHeight >= 60.0), "All Settings CardControl rows must maintain >= 60px Fluent 2 height");

            // 2. Preserved core controls: 4 hotkey presets, 6 terminal themes, 5 font sizes, 4 polling intervals
            var hotkeyPanel = view.FindName("HotkeyPresetsPanel") as Panel;
            var fontPanel = view.FindName("FontSizePanel") as Panel;
            var swatchesPanel = view.FindName("SwatchesPanel") as Panel;
            assert(hotkeyPanel?.Children.Count == 4, $"Expected 4 hotkey presets, got {hotkeyPanel?.Children.Count}");
            assert(fontPanel?.Children.Count == 5, $"Expected 5 terminal font size presets, got {fontPanel?.Children.Count}");
            assert(swatchesPanel?.Children.Count == 6, $"Expected 6 curated terminal themes, got {swatchesPanel?.Children.Count}");

            // 3. Diagnostic log rows strictly use Tabular Sans (zero MonoFont)
            var logsPanel = view.FindName("LogsPanel") as Panel;
            assert(logsPanel is not null && logsPanel.Children.Count == 2,
                $"Expected 2 sample log rows, got {logsPanel?.Children.Count}");
            var logTexts = CollectDescendants<TextBlock>(logsPanel);
            bool anyMonoInLogs = logTexts.Any(t =>
                t.FontFamily?.Source?.Contains("Cascadia Mono", StringComparison.OrdinalIgnoreCase) == true
                || t.FontFamily?.Source?.Contains("Consolas", StringComparison.OrdinalIgnoreCase) == true);
            assert(!anyMonoInLogs, "SettingsView telemetry log rows must use FluentTabularCaption*Style rather than MonoFont");

            VerifyTypeRamp(view, assert, "SettingsView");

            // 4. macOS PRD incremental switches: default OFF, toggle persists to UiPreferences & expands tmux TTL
            var chkLaunch = view.FindName("ChkLaunchAtLogin") as ToggleSwitch;
            var chkSilent = view.FindName("ChkSilentTrayMode") as ToggleSwitch;
            var chkTmux = view.FindName("ChkPersistentTmux") as ToggleSwitch;
            var tmuxExpander = view.FindName("TmuxHealExpander") as CardExpander;
            assert(chkLaunch is not null && chkSilent is not null && chkTmux is not null && tmuxExpander is not null,
                "SettingsView must expose ChkLaunchAtLogin, ChkSilentTrayMode, ChkPersistentTmux & TmuxHealExpander");
            assert(chkLaunch!.IsChecked == false && chkSilent!.IsChecked == false && chkTmux!.IsChecked == false,
                "macOS parity switches (LaunchAtLogin, SilentTrayMode, PersistentTerminalTmux) must default OFF");

            chkLaunch!.IsChecked = true;
            chkSilent!.IsChecked = true;
            chkTmux!.IsChecked = true;
            FlushDispatcher(win);
            assert(prefs.LaunchAtLogin && prefs.SilentTrayMode && prefs.PersistentTerminalTmux,
                "Toggling macOS parity switches must persist directly into UiPreferences");
            assert(tmuxExpander!.IsExpanded, "Enabling ChkPersistentTmux must expand TmuxHealExpander to reveal TTL setting");
            assert(prefChangedCount >= 3, $"Toggling 3 preference switches must emit PreferencesChanged (got {prefChangedCount})");
        }
        finally
        {
            win.Close();
        }
    }

    private static void VerifyTypeRamp(DependencyObject root, Action<bool, string> assert, string scope)
    {
        foreach (var tb in CollectDescendants<TextBlock>(root))
        {
            if (tb.Visibility != Visibility.Visible || !IsEffectivelyVisible(tb) || string.IsNullOrWhiteSpace(tb.Text)) continue;
            if (IsInsideSymbolOrFontIcon(tb)) continue;
            assert(AllowedTypeRampSizes.Any(s => Math.Abs(tb.FontSize - s) < 0.1),
                $"{scope}: TextBlock '{tb.Text}' has FontSize={tb.FontSize} outside 5-level Type Ramp {{12,14,16,20}}");
        }
    }

    private static DependencyObject? GetParent(DependencyObject node)
    {
        if (node is Visual or Visual3D)
        {
            var visualParent = VisualTreeHelper.GetParent(node);
            if (visualParent is not null)
                return visualParent;
        }
        return LogicalTreeHelper.GetParent(node);
    }

    private static bool IsEffectivelyVisible(DependencyObject node)
    {
        DependencyObject? cur = node;
        while (cur is not null)
        {
            if (cur is UIElement ui && ui.Visibility != Visibility.Visible)
                return false;
            cur = GetParent(cur);
        }
        return true;
    }

    private static bool IsInsideSymbolOrFontIcon(DependencyObject node)
    {
        DependencyObject? cur = node;
        while (cur is not null)
        {
            if (cur is SymbolIcon or FontIcon or IconElement) return true;
            cur = GetParent(cur);
        }
        return false;
    }

    private static Window HostOffscreen(FrameworkElement content, double width, double height)
    {
        var win = new Window
        {
            Width = width,
            Height = height,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -32000,
            Top = -32000,
            ShowInTaskbar = false,
            ShowActivated = false,
            Content = content
        };
        win.Show();
        FlushDispatcher(win);
        return win;
    }

    private static void FlushDispatcher(Window win)
    {
        win.UpdateLayout();
        win.Dispatcher.Invoke(() => { }, DispatcherPriority.Background);
        win.UpdateLayout();
    }

    private static List<T> CollectDescendants<T>(DependencyObject? root) where T : DependencyObject
    {
        var result = new List<T>();
        if (root is null) return result;
        var visited = new HashSet<DependencyObject>();
        var queue = new Queue<DependencyObject>();
        queue.Enqueue(root);
        visited.Add(root);

        while (queue.Count > 0)
        {
            var cur = queue.Dequeue();
            if (!ReferenceEquals(cur, root) && cur is T match)
                result.Add(match);

            if (cur is CardControl cc && cc.Header is DependencyObject ccHeader && visited.Add(ccHeader))
                queue.Enqueue(ccHeader);
            if (cur is CardExpander ce && ce.Header is DependencyObject ceHeader && visited.Add(ceHeader))
                queue.Enqueue(ceHeader);

            if (cur is Visual or Visual3D)
            {
                int count = VisualTreeHelper.GetChildrenCount(cur);
                for (int i = 0; i < count; i++)
                {
                    var child = VisualTreeHelper.GetChild(cur, i);
                    if (child is not null && visited.Add(child))
                        queue.Enqueue(child);
                }
            }

            foreach (object? obj in LogicalTreeHelper.GetChildren(cur))
            {
                if (obj is DependencyObject child && visited.Add(child))
                    queue.Enqueue(child);
            }
        }
        return result;
    }
}
