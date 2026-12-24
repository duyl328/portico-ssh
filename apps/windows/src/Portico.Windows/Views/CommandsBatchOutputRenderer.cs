using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Portico.Windows.Controls;
using Portico.Windows.Models;
using Wpf.Ui.Controls;
using TextBlock = System.Windows.Controls.TextBlock;
using TextBox = System.Windows.Controls.TextBox;

namespace Portico.Windows.Views;

internal sealed record HostExecResult(
    HostItem Host,
    string Status,
    bool IsSuccess,
    int? ExitCode,
    long DurationMs,
    string Output);

internal sealed class PlaybookStepRowUi
{
    public Border StatusPillHost { get; init; } = null!;
    public TextBlock MetaText { get; init; } = null!;
    public Border OutputBorder { get; init; } = null!;
    public TextBox OutputBox { get; init; } = null!;
    public SymbolIcon ToggleIcon { get; init; } = null!;
}

internal sealed class PlaybookHostProgressUi
{
    public TextBlock HostSummary { get; init; } = null!;
    public List<PlaybookStepRowUi> Steps { get; init; } = new();
}

/// <summary>
/// Builds structured Fluent 2 execution output cards for single/multi-host atomic command runs
/// and step-by-step playbook runs. Obeys Phase 2 font purity (tabular sans for all host names,
/// counts, exit codes, and durations; MonoFont strictly inside terminal output code boxes)
/// and quiet healthy status styling.
/// </summary>
internal static class CommandsBatchOutputRenderer
{
    public static Border BuildStatusPill(string label, string tone)
    {
        if (tone == "success")
        {
            var okPill = FleetUiPrimitives.CreateSubtleTag(
                label,
                bgKey: "QuietLatencyBgBrush",
                fgKey: "TextFillColorSecondaryBrush",
                dotBrushKey: "StatusOnlineBrush",
                tabular: true);
            okPill.Margin = new Thickness(0);
            return okPill;
        }

        (string bgKey, string fgKey, string? borderKey, bool bold) = tone switch
        {
            "warning" => ("StatusWarnBgBrush", "StatusWarnBrush", null, true),
            "handover" => ("HandoverSoftBrush", "HandoverBrush", null, true),
            "danger" => ("StatusDangerBgBrush", "StatusDangerBrush", null, true),
            _ => ("QuietTierBgBrush", "TextFillColorSecondaryBrush", "QuietTierBorderBrush", false)
        };

        var pill = FleetUiPrimitives.CreateSubtleTag(
            label,
            bgKey: bgKey,
            fgKey: fgKey,
            bold: bold,
            borderBrushKey: borderKey,
            tabular: true);
        pill.Margin = new Thickness(0);
        return pill;
    }

    public static Card BuildHostExecResultCard(HostExecResult result, bool expandedByDefault)
    {
        var card = new Card
        {
            Padding = new Thickness(12, 10, 12, 10),
            Margin = new Thickness(0, 0, 0, 6)
        };
        card.SetResourceReference(FrameworkElement.StyleProperty, "FluentSurfaceCard");
        if (!result.IsSuccess)
            card.SetResourceReference(Control.BorderBrushProperty, "StatusDangerBorderBrush");

        var root = new StackPanel();
        var header = new DockPanel { Cursor = Cursors.Hand };

        var rightMeta = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };
        string statusText = result.IsSuccess ? "成功" : DisplayFormatters.FormatAiStatusLabel(result.Status);
        string statusTone = result.IsSuccess ? "success" : DisplayFormatters.ResolveAiStatusTone(result.Status);
        if (!result.IsSuccess && statusTone == "success")
            statusTone = "danger";
        rightMeta.Children.Add(BuildStatusPill(statusText, statusTone));

        if (result.ExitCode is not null)
        {
            var exitPill = BuildStatusPill($"exit {result.ExitCode}", result.ExitCode == 0 ? "muted" : "danger");
            exitPill.Margin = new Thickness(6, 0, 0, 0);
            rightMeta.Children.Add(exitPill);
        }

        var durTxt = FleetUiPrimitives.CreateCaptionText($"{result.DurationMs}ms", muted: true, tabular: true);
        durTxt.Margin = new Thickness(8, 0, 8, 0);
        rightMeta.Children.Add(durTxt);

        var toggleIcon = new SymbolIcon(expandedByDefault ? SymbolRegular.ChevronDown20 : SymbolRegular.ChevronRight20)
        {
            FontSize = 14,
            VerticalAlignment = VerticalAlignment.Center
        };
        toggleIcon.SetResourceReference(Control.ForegroundProperty, "TextFillColorSecondaryBrush");
        rightMeta.Children.Add(toggleIcon);

        DockPanel.SetDock(rightMeta, Dock.Right);
        header.Children.Add(rightMeta);

        var leftInfo = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };
        var hostTxt = FleetUiPrimitives.CreateBodyStrongText(result.Host.Name, tabular: true);
        hostTxt.Margin = new Thickness(0, 0, 6, 0);
        leftInfo.Children.Add(hostTxt);
        leftInfo.Children.Add(HostTierBadgeFactory.Create(result.Host.EffectiveTier, compact: true));
        header.Children.Add(leftInfo);
        root.Children.Add(header);

        var (outContainer, _) = BuildTerminalOutputBox(result.Output, expandedByDefault, maxHeight: 140);
        root.Children.Add(outContainer);

        header.MouseLeftButtonUp += (_, _) =>
        {
            bool next = outContainer.Visibility != Visibility.Visible;
            outContainer.Visibility = next ? Visibility.Visible : Visibility.Collapsed;
            toggleIcon.Symbol = next ? SymbolRegular.ChevronDown20 : SymbolRegular.ChevronRight20;
        };

        card.Content = root;
        return card;
    }

    public static (Card CardElement, PlaybookHostProgressUi ProgressUi) BuildPlaybookHostCard(
        HostItem target,
        PlaybookItem pb,
        IReadOnlyList<string> stepRefs)
    {
        var hostCard = new Card
        {
            Padding = new Thickness(12, 10, 12, 10),
            Margin = new Thickness(0, 0, 0, 6)
        };
        hostCard.SetResourceReference(FrameworkElement.StyleProperty, "FluentSurfaceCard");

        var hostStack = new StackPanel();
        var hostHeader = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };

        var hostSummary = FleetUiPrimitives.CreateCaptionText($"0/{pb.Steps.Count} 步完成", muted: false, tabular: true);
        DockPanel.SetDock(hostSummary, Dock.Right);
        hostHeader.Children.Add(hostSummary);

        var left = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };
        var hName = FleetUiPrimitives.CreateBodyStrongText(target.Name, tabular: true);
        hName.Margin = new Thickness(0, 0, 6, 0);
        left.Children.Add(hName);
        left.Children.Add(HostTierBadgeFactory.Create(target.EffectiveTier, compact: true));
        hostHeader.Children.Add(left);
        hostStack.Children.Add(hostHeader);

        var rows = new List<PlaybookStepRowUi>();
        for (int i = 0; i < pb.Steps.Count; i++)
        {
            var stepRowContainer = new StackPanel { Margin = new Thickness(0, 4, 0, 0) };
            var stepLine = new DockPanel { Cursor = Cursors.Hand };

            var right = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center
            };
            var metaText = FleetUiPrimitives.CreateCaptionText("", muted: true, tabular: true);
            metaText.Margin = new Thickness(0, 0, 8, 0);
            right.Children.Add(metaText);

            var pillHost = new Border
            {
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 6, 0),
                Child = BuildStatusPill("等待中", "muted")
            };
            right.Children.Add(pillHost);

            var toggleIcon = new SymbolIcon(SymbolRegular.ChevronRight20)
            {
                FontSize = 14,
                VerticalAlignment = VerticalAlignment.Center,
                Visibility = Visibility.Collapsed
            };
            toggleIcon.SetResourceReference(Control.ForegroundProperty, "TextFillColorSecondaryBrush");
            right.Children.Add(toggleIcon);

            DockPanel.SetDock(right, Dock.Right);
            stepLine.Children.Add(right);

            // Step label uses tabular sans (NOT MonoFont) per Phase 2 Font Purity
            var stepTitle = FleetUiPrimitives.CreateCaptionText(
                $"[{i + 1}/{pb.Steps.Count}] {stepRefs[i]}",
                mono: false,
                muted: false,
                tabular: true);
            stepTitle.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorPrimaryBrush");
            stepTitle.TextTrimming = TextTrimming.CharacterEllipsis;
            stepLine.Children.Add(stepTitle);

            var (outBorder, outBox) = BuildTerminalOutputBox("", expanded: false, maxHeight: 110);

            stepLine.MouseLeftButtonUp += (_, _) =>
            {
                if (string.IsNullOrEmpty(outBox.Text)) return;
                bool next = outBorder.Visibility != Visibility.Visible;
                outBorder.Visibility = next ? Visibility.Visible : Visibility.Collapsed;
                toggleIcon.Symbol = next ? SymbolRegular.ChevronDown20 : SymbolRegular.ChevronRight20;
            };

            stepRowContainer.Children.Add(stepLine);
            stepRowContainer.Children.Add(outBorder);
            hostStack.Children.Add(stepRowContainer);

            rows.Add(new PlaybookStepRowUi
            {
                StatusPillHost = pillHost,
                MetaText = metaText,
                OutputBorder = outBorder,
                OutputBox = outBox,
                ToggleIcon = toggleIcon
            });
        }

        hostCard.Content = hostStack;
        return (hostCard, new PlaybookHostProgressUi
        {
            HostSummary = hostSummary,
            Steps = rows
        });
    }

    private static (Border Container, TextBox OutputBox) BuildTerminalOutputBox(string text, bool expanded, double maxHeight)
    {
        var outContainer = new Border
        {
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10, 8, 10, 8),
            Margin = new Thickness(0, 6, 0, 2),
            Visibility = expanded ? Visibility.Visible : Visibility.Collapsed
        };
        outContainer.SetResourceReference(Border.BackgroundProperty, "TerminalBgBrush");

        var outBox = new TextBox
        {
            Text = text,
            IsReadOnly = true,
            TextWrapping = TextWrapping.Wrap,
            MaxHeight = maxHeight,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(0),
            Background = Brushes.Transparent,
            FontSize = 12
        };
        outBox.SetResourceReference(Control.FontFamilyProperty, "MonoFont");
        outBox.SetResourceReference(TextBox.ForegroundProperty, "TerminalFgBrush");
        outContainer.Child = outBox;
        return (outContainer, outBox);
    }
}
