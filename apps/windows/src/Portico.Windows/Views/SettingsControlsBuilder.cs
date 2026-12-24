using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using Portico.Windows.Models;
using Portico.Windows.Services;
using Portico.Windows.Themes;

namespace Portico.Windows.Views;

/// <summary>
/// Builds dynamic Fluent 2 controls for <see cref="SettingsView"/>: hotkey preset segmented buttons,
/// terminal font-size buttons, 6 curated terminal color-theme swatches, and tabular diagnostic log rows.
/// Strictly uses <see cref="FrameworkElement.SetResourceReference"/>, the 5-level Type Ramp (12/14/16/20),
/// and quiet healthy semantic surfaces.
/// </summary>
internal static class SettingsControlsBuilder
{
    public static readonly double[] TerminalFontSizePresets = [11.0, 12.0, 13.0, 14.0, 16.0];

    public static void PopulateHotkeyPresets(
        Panel panel,
        string activePreset,
        Action<string> onSelected)
    {
        panel.Children.Clear();
        foreach (string preset in GlobalHotkeyService.Presets)
        {
            bool active = string.Equals(activePreset, preset, StringComparison.OrdinalIgnoreCase);
            var rb = new RadioButton
            {
                Content = preset,
                GroupName = "HotkeyPresetGroup",
                IsChecked = active,
                Padding = new Thickness(9, 3, 9, 3),
                FontSize = 12
            };
            rb.SetResourceReference(FrameworkElement.StyleProperty, "FluentSegmentedButton");
            Typography.SetNumeralAlignment(rb, FontNumeralAlignment.Tabular);
            AutomationProperties.SetAutomationId(rb, $"HotkeyPreset_{preset}");
            rb.Checked += (_, _) => onSelected(preset);
            panel.Children.Add(rb);
        }
    }

    public static void PopulateFontSizes(
        Panel panel,
        double activeFontSize,
        Action<double> onSelected)
    {
        panel.Children.Clear();
        foreach (double sz in TerminalFontSizePresets)
        {
            bool active = Math.Abs(activeFontSize - sz) < 0.1;
            var rb = new RadioButton
            {
                Content = $"{sz:F0}",
                GroupName = "TermFontSizeGroup",
                IsChecked = active,
                Padding = new Thickness(9, 3, 9, 3),
                FontSize = 12
            };
            rb.SetResourceReference(FrameworkElement.StyleProperty, "FluentSegmentedButton");
            Typography.SetNumeralAlignment(rb, FontNumeralAlignment.Tabular);
            AutomationProperties.SetAutomationId(rb, $"TermFontSize_{sz:F0}");
            rb.Checked += (_, _) => onSelected(sz);
            panel.Children.Add(rb);
        }
    }

    public static void PopulateTerminalSwatches(
        Panel panel,
        string activeThemeId,
        Action<string> onSelected)
    {
        panel.Children.Clear();
        foreach (var pal in TerminalPalettes.All)
        {
            bool selected = string.Equals(activeThemeId, pal.Id, StringComparison.OrdinalIgnoreCase)
                            || (TerminalPalettes.IsFollowTheme(activeThemeId) && TerminalPalettes.IsFollowTheme(pal.Id));

            var card = new Border
            {
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(10, 7, 12, 7),
                Margin = new Thickness(0, 0, 8, 8),
                Cursor = Cursors.Hand,
                BorderThickness = new Thickness(selected ? 1.5 : 1),
                UseLayoutRounding = true,
                SnapsToDevicePixels = true
            };
            card.SetResourceReference(Border.BackgroundProperty,
                selected ? "ControlFillColorDefaultBrush" : "SubtleFillColorSecondaryBrush");
            card.SetResourceReference(Border.BorderBrushProperty,
                selected ? "AccentFillColorDefaultBrush" : "CardStrokeColorDefaultBrush");
            AutomationProperties.SetAutomationId(card, $"TerminalSwatch_{pal.Id}");

            if (!selected)
            {
                card.MouseEnter += (_, _) =>
                    card.SetResourceReference(Border.BackgroundProperty, "SubtleFillColorTertiaryBrush");
                card.MouseLeave += (_, _) =>
                    card.SetResourceReference(Border.BackgroundProperty, "SubtleFillColorSecondaryBrush");
            }

            var sp = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            sp.Children.Add(new Border
            {
                Width = 18,
                Height = 18,
                CornerRadius = new CornerRadius(4),
                Margin = new Thickness(0, 0, 8, 0),
                Background = new SolidColorBrush(pal.Background),
                BorderBrush = new SolidColorBrush(pal.Accent),
                BorderThickness = new Thickness(1.5),
                Child = new Ellipse { Width = 6, Height = 6, Fill = new SolidColorBrush(pal.Accent) }
            });

            var titleBlock = FleetUiPrimitives.CreateCaptionText(pal.Title, muted: false);
            titleBlock.FontWeight = selected ? FontWeights.SemiBold : FontWeights.Normal;
            titleBlock.SetResourceReference(TextBlock.ForegroundProperty,
                selected ? "TextFillColorPrimaryBrush" : "TextFillColorSecondaryBrush");
            sp.Children.Add(titleBlock);

            card.Child = sp;
            card.MouseLeftButtonDown += (_, _) => onSelected(pal.Id);
            panel.Children.Add(card);
        }
    }

    public static void PopulateLogs(
        Panel panel,
        IReadOnlyList<TelemetryLogEntryModel> allLogs,
        string filterTag)
    {
        panel.Children.Clear();

        var items = filterTag switch
        {
            "gui" => allLogs.Where(IsClientGuiEntry).ToList(),
            "daemon" => allLogs.Where(l => !IsClientGuiEntry(l)).ToList(),
            "warn_error" => allLogs.Where(l =>
                l.Level.Equals("error", StringComparison.OrdinalIgnoreCase)
                || l.Level.Equals("warn", StringComparison.OrdinalIgnoreCase)).ToList(),
            _ => allLogs.ToList()
        };

        if (items.Count == 0)
        {
            string emptyMsg = filterTag switch
            {
                "gui" => "暂无客户端 GUI 运行日志。",
                "daemon" => "暂无守护进程运行日志。",
                "warn_error" => "今日暂无告警或错误记录。",
                _ => "暂无运行日志。"
            };
            panel.Children.Add(FleetUiPrimitives.CreateCaptionText(emptyMsg, muted: true));
            return;
        }

        foreach (var l in items.Take(200))
            panel.Children.Add(BuildLogRow(l));
    }

    private static UIElement BuildLogRow(TelemetryLogEntryModel l)
    {
        bool isGui = IsClientGuiEntry(l);
        var dp = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };

        if (l.DurationMs is not null)
        {
            var durationTxt = FleetUiPrimitives.CreateCaptionText($"{l.DurationMs}ms", muted: true, tabular: true);
            durationTxt.Margin = new Thickness(8, 0, 0, 0);
            DockPanel.SetDock(durationTxt, Dock.Right);
            dp.Children.Add(durationTxt);
        }

        var timeBlock = FleetUiPrimitives.CreateCaptionText(FormatLogTime(l.Ts), muted: true, tabular: true);
        timeBlock.Width = 60;
        DockPanel.SetDock(timeBlock, Dock.Left);
        dp.Children.Add(timeBlock);

        string lvlKey = l.Level.Equals("error", StringComparison.OrdinalIgnoreCase)
            ? "StatusDangerBrush"
            : l.Level.Equals("warn", StringComparison.OrdinalIgnoreCase)
                ? "StatusWarnBrush"
                : "TextFillColorTertiaryBrush";
        var lvl = FleetUiPrimitives.CreateCaptionText(l.Level.ToUpperInvariant(), muted: false, tabular: true);
        lvl.Width = 46;
        lvl.FontWeight = FontWeights.SemiBold;
        lvl.SetResourceReference(TextBlock.ForegroundProperty, lvlKey);
        DockPanel.SetDock(lvl, Dock.Left);
        dp.Children.Add(lvl);

        var sourcePill = FleetUiPrimitives.CreateSubtleTag(
            isGui ? "GUI" : "Daemon",
            bgKey: "QuietTierBgBrush",
            fgKey: "TextFillColorSecondaryBrush",
            bold: false,
            borderBrushKey: "QuietTierBorderBrush");
        sourcePill.Margin = new Thickness(0, 0, 8, 0);
        DockPanel.SetDock(sourcePill, Dock.Left);
        dp.Children.Add(sourcePill);

        string hostPart = string.IsNullOrWhiteSpace(l.Host) ? "" : $" @{l.Host}";
        string codePart = string.IsNullOrWhiteSpace(l.ErrorCode) ? "" : $" [{l.ErrorCode}]";
        string detailPart = string.IsNullOrWhiteSpace(l.Detail) ? "" : $" — {l.Detail}";
        var msgBlock = FleetUiPrimitives.CreateCaptionText(
            $"{l.Category}.{l.Event}{hostPart}{codePart}{detailPart}",
            muted: false,
            tabular: true);
        msgBlock.TextTrimming = TextTrimming.CharacterEllipsis;
        msgBlock.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorPrimaryBrush");
        dp.Children.Add(msgBlock);

        dp.ToolTip =
            $"{l.Ts}  [{l.Level.ToUpperInvariant()}]  {(isGui ? "GUI" : "Daemon")} ({l.Source ?? "porticod"})\n"
            + $"Event: {l.Category}.{l.Event}"
            + (string.IsNullOrWhiteSpace(l.Host) ? "" : $"\nHost: {l.Host}")
            + (string.IsNullOrWhiteSpace(l.ErrorCode) ? "" : $"\nCode: {l.ErrorCode}")
            + (l.DurationMs is null ? "" : $"\nDuration: {l.DurationMs}ms")
            + (string.IsNullOrWhiteSpace(l.Detail) ? "" : $"\nDetail: {l.Detail}");
        return dp;
    }

    private static bool IsClientGuiEntry(TelemetryLogEntryModel entry)
        => string.Equals(entry.Source, "windows-wpf", StringComparison.OrdinalIgnoreCase);

    private static string FormatLogTime(string? ts)
    {
        if (!string.IsNullOrWhiteSpace(ts)
            && DateTimeOffset.TryParse(ts, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dto))
        {
            return dto.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        }
        return "--:--:--";
    }
}
