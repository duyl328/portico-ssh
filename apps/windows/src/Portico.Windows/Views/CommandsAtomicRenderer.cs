using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Portico.Windows.Models;
using Wpf.Ui.Controls;
using MenuItem = System.Windows.Controls.MenuItem;
using TextBlock = System.Windows.Controls.TextBlock;
using UiButton = Wpf.Ui.Controls.Button;

namespace Portico.Windows.Views;

internal sealed record AtomicCommandCallbacks(
    Func<AtomicCommandItem, Task> OnRun,
    Func<AtomicCommandItem, Task> OnEdit,
    Func<AtomicCommandItem, Task> OnRemove,
    Action<string, string> OnCopyText);

/// <summary>
/// Renders Atomic Commands as independent 60-64px Fluent 2 <see cref="CardControl"/> row cards
/// (4px vertical spacing) with macOS-parity semantic intent, strictly scoped MonoFont command
/// template blocks, quiet classification/risk tags, max 1 frameless right ghost action,
/// hover-reveal secondary actions, and full ContextMenu coverage.
/// Also provides shared quiet primitives reused by sibling command renderers.
/// </summary>
internal static class CommandsAtomicRenderer
{
    public static void RenderCommands(
        Panel panel,
        IReadOnlyList<AtomicCommandItem> cmds,
        AtomicCommandCallbacks cb)
    {
        panel.Children.Clear();
        if (cmds.Count == 0)
        {
            panel.Children.Add(BuildEmptyCard("尚未保存原子指令。点击右上角「新建指令」添加人与 AI 共享的可复用运维模板。"));
            return;
        }

        foreach (var cmd in cmds)
            panel.Children.Add(BuildAtomicCommandCard(cmd, cb));
    }

    private static CardControl BuildAtomicCommandCard(AtomicCommandItem cmd, AtomicCommandCallbacks cb)
    {
        var headerGrid = new Grid { Margin = new Thickness(0, 0, 10, 0) };
        var bodyGrid = new Grid();
        bodyGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        bodyGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var iconBox = BuildLeadingIconBox(SymbolRegular.Code20, ResolveRiskIconBrushKey(cmd.RiskLevel));
        Grid.SetColumn(iconBox, 0);
        bodyGrid.Children.Add(iconBox);

        var infoStack = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(12, 0, 0, 0)
        };

        // Line 1: Constrained Grid (Star name + Auto tags) so long command names truncate cleanly
        var titleRow = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center
        };
        titleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        titleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var nameText = FleetUiPrimitives.CreateBodyStrongText(cmd.Name);
        nameText.TextTrimming = TextTrimming.CharacterEllipsis;
        nameText.ToolTip = cmd.Name;
        Grid.SetColumn(nameText, 0);
        titleRow.Children.Add(nameText);

        var tags = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };
        tags.Children.Add(BuildRiskPill(cmd.RiskLevel));

        if (cmd.Params.Count > 0)
        {
            tags.Children.Add(FleetUiPrimitives.CreateSubtleTag(
                $"{cmd.Params.Count} 参数",
                bgKey: "QuietTierBgBrush",
                fgKey: "TextFillColorSecondaryBrush",
                borderBrushKey: "QuietTierBorderBrush",
                tabular: true));
        }

        foreach (string tag in cmd.TargetTags.Where(t => !string.IsNullOrWhiteSpace(t)).Take(2))
        {
            tags.Children.Add(FleetUiPrimitives.CreateSubtleTag(
                tag.Trim(),
                bgKey: "QuietTierBgBrush",
                fgKey: "TextFillColorSecondaryBrush",
                borderBrushKey: "QuietTierBorderBrush",
                tabular: true));
        }

        Grid.SetColumn(tags, 1);
        titleRow.Children.Add(tags);
        infoStack.Children.Add(titleRow);

        // Line 2: macOS incremental semantic purpose / description
        string purpose = ResolveAtomicPurpose(cmd);
        var purposeBlock = FleetUiPrimitives.CreateCaptionText(purpose, mono: false, muted: false);
        purposeBlock.TextTrimming = TextTrimming.CharacterEllipsis;
        purposeBlock.Margin = new Thickness(0, 2, 0, 0);
        purposeBlock.ToolTip = purpose;
        AutomationProperties.SetAutomationId(purposeBlock, $"AtomicPurpose_{cmd.Name}");
        infoStack.Children.Add(purposeBlock);

        // Line 3: Recessed Shell command template code block (sole MonoFont element on the card)
        infoStack.Children.Add(BuildCommandCodeBlock(cmd.CommandTemplate, $"AtomicTemplate_{cmd.Name}"));

        Grid.SetColumn(infoStack, 1);
        bodyGrid.Children.Add(infoStack);
        headerGrid.Children.Add(bodyGrid);

        // Right column: strictly max 1 lightweight frameless ghost primary button
        var btnRun = BuildGhostPrimaryButton(
            "执行",
            $"BtnAtomicRun_{cmd.Name}",
            $"在当前目标主机执行 {cmd.Name}",
            () => cb.OnRun(cmd));

        var card = new CardControl
        {
            Header = headerGrid,
            Content = btnRun,
            MinHeight = 62,
            Padding = new Thickness(14, 10, 14, 10),
            CornerRadius = new CornerRadius(6),
            Margin = new Thickness(0, 0, 0, 4),
            ContextMenu = BuildAtomicContextMenu(cmd, cb)
        };
        AutomationProperties.SetAutomationId(card, $"AtomicCommandCard_{cmd.Name}");

        // Zero-footprint hover-reveal secondary actions (edit / delete)
        var hoverTools = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };
        hoverTools.Children.Add(BuildHoverSubtleButton(
            "编辑",
            $"BtnAtomicEdit_{cmd.Name}",
            $"编辑原子指令 {cmd.Name}",
            danger: false,
            () => cb.OnEdit(cmd)));
        hoverTools.Children.Add(BuildHoverSubtleButton(
            "删除",
            $"BtnAtomicDelete_{cmd.Name}",
            $"删除原子指令 {cmd.Name}",
            danger: true,
            () => cb.OnRemove(cmd)));

        var overlay = FleetUiPrimitives.CreateCardHeaderOverlay(card, hoverTools);
        overlay.VerticalAlignment = VerticalAlignment.Center;
        AutomationProperties.SetAutomationId(overlay, $"AtomicHoverOverlay_{cmd.Name}");
        headerGrid.Children.Add(overlay);

        return card;
    }

    public static string ResolveAtomicPurpose(AtomicCommandItem cmd)
    {
        if (!string.IsNullOrWhiteSpace(cmd.Description))
            return cmd.Description.Trim();
        return CommandSuggestionItem.ResolveCommandPurpose(cmd.CommandTemplate);
    }

    public static Border BuildLeadingIconBox(SymbolRegular symbol, string iconBrushKey = "TextFillColorSecondaryBrush")
    {
        var box = new Border
        {
            Width = 32,
            Height = 32,
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Center,
            UseLayoutRounding = true,
            SnapsToDevicePixels = true
        };
        box.SetResourceReference(Border.BackgroundProperty, "QuietTierBgBrush");
        box.SetResourceReference(Border.BorderBrushProperty, "QuietTierBorderBrush");

        var icon = new SymbolIcon(symbol)
        {
            FontSize = 15,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        icon.SetResourceReference(Control.ForegroundProperty, iconBrushKey);
        box.Child = icon;
        return box;
    }

    public static Border BuildCommandCodeBlock(string commandText, string automationId, bool bold = false)
    {
        var codeBorder = new Border
        {
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(7, 2, 7, 2),
            Margin = new Thickness(0, 4, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Left,
            UseLayoutRounding = true,
            SnapsToDevicePixels = true
        };
        codeBorder.SetResourceReference(Border.BackgroundProperty, "InsetSurfaceBgBrush");

        var codeText = FleetUiPrimitives.CreateCaptionText(commandText, mono: true, muted: false);
        codeText.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorPrimaryBrush");
        if (bold)
            codeText.FontWeight = FontWeights.SemiBold;
        codeText.TextTrimming = TextTrimming.CharacterEllipsis;
        codeText.ToolTip = commandText;
        AutomationProperties.SetAutomationId(codeText, automationId);
        codeBorder.Child = codeText;
        return codeBorder;
    }

    public static Border BuildRiskPill(string riskLevel)
    {
        bool isHigh = riskLevel.Contains("high", StringComparison.OrdinalIgnoreCase);
        bool isRead = riskLevel.Contains("read", StringComparison.OrdinalIgnoreCase);

        if (isRead)
        {
            // Phase 2 Healthy State is Quiet: L1 read-only stays neutral gray with a single 6px soft green dot
            return FleetUiPrimitives.CreateSubtleTag(
                "L1 只读",
                bgKey: "QuietLatencyBgBrush",
                fgKey: "TextFillColorSecondaryBrush",
                dotBrushKey: "StatusOnlineBrush",
                tabular: true);
        }

        return FleetUiPrimitives.CreateSubtleTag(
            isHigh ? "L3 高危" : "L2 受控",
            bgKey: isHigh ? "StatusDangerBgBrush" : "StatusWarnBgBrush",
            fgKey: isHigh ? "StatusDangerBrush" : "StatusWarnBrush",
            bold: true,
            tabular: true);
    }

    public static UiButton BuildGhostPrimaryButton(
        string label,
        string automationId,
        string tooltip,
        Func<Task> onClick,
        string fgBrushKey = "AccentFillColorDefaultBrush")
    {
        var btn = new UiButton
        {
            Content = label,
            Appearance = ControlAppearance.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(10, 4, 10, 4),
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = tooltip
        };
        btn.SetResourceReference(Control.ForegroundProperty, fgBrushKey);
        AutomationProperties.SetAutomationId(btn, automationId);
        btn.Click += async (_, e) =>
        {
            e.Handled = true;
            btn.IsEnabled = false;
            try { await onClick(); }
            finally { btn.IsEnabled = true; }
        };
        return btn;
    }

    public static UiButton BuildHoverSubtleButton(
        string label,
        string automationId,
        string tooltip,
        bool danger,
        Func<Task> onClick)
    {
        var btn = new UiButton
        {
            Content = label,
            Appearance = ControlAppearance.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(7, 3, 7, 3),
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = tooltip
        };
        btn.SetResourceReference(
            Control.ForegroundProperty,
            danger ? "StatusDangerBrush" : "TextFillColorSecondaryBrush");
        AutomationProperties.SetAutomationId(btn, automationId);
        btn.Click += async (_, e) =>
        {
            e.Handled = true;
            btn.IsEnabled = false;
            try { await onClick(); }
            finally { btn.IsEnabled = true; }
        };
        return btn;
    }

    public static Card BuildEmptyCard(string message)
    {
        var card = new Card
        {
            Padding = new Thickness(20, 24, 20, 24),
            HorizontalContentAlignment = HorizontalAlignment.Stretch
        };
        card.SetResourceReference(FrameworkElement.StyleProperty, "FluentSurfaceCard");

        var tb = FleetUiPrimitives.CreateCaptionText(message, muted: true);
        tb.TextWrapping = TextWrapping.Wrap;
        tb.TextAlignment = TextAlignment.Center;
        tb.HorizontalAlignment = HorizontalAlignment.Center;
        card.Content = tb;
        return card;
    }

    public static MenuItem MakeMenuItem(
        string header,
        SymbolRegular symbol,
        Action onClick,
        bool danger = false)
    {
        var icon = new SymbolIcon(symbol) { FontSize = 14 };
        icon.SetResourceReference(Control.ForegroundProperty, danger ? "StatusDangerBrush" : "TextFillColorSecondaryBrush");
        var mi = new MenuItem { Header = header, Icon = icon };
        if (danger)
            mi.SetResourceReference(Control.ForegroundProperty, "StatusDangerBrush");
        mi.Click += (_, _) => onClick();
        return mi;
    }

    private static string ResolveRiskIconBrushKey(string riskLevel)
    {
        if (riskLevel.Contains("high", StringComparison.OrdinalIgnoreCase)) return "StatusDangerBrush";
        if (riskLevel.Contains("read", StringComparison.OrdinalIgnoreCase)) return "TextFillColorSecondaryBrush";
        return "StatusWarnBrush";
    }

    private static ContextMenu BuildAtomicContextMenu(AtomicCommandItem cmd, AtomicCommandCallbacks cb)
    {
        var menu = new ContextMenu();
        menu.Items.Add(MakeMenuItem("执行原子指令", SymbolRegular.WindowConsole20, () => _ = cb.OnRun(cmd)));
        menu.Items.Add(MakeMenuItem("编辑指令", SymbolRegular.Edit20, () => _ = cb.OnEdit(cmd)));
        menu.Items.Add(MakeMenuItem("复制命令模板", SymbolRegular.Copy16, () => cb.OnCopyText(cmd.CommandTemplate, $"已复制命令模板「{cmd.Name}」")));
        menu.Items.Add(new Separator());
        menu.Items.Add(MakeMenuItem("删除指令", SymbolRegular.Delete20, () => _ = cb.OnRemove(cmd), danger: true));
        return menu;
    }
}
