using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Portico.Windows.Views;
using Wpf.Ui.Controls;
using MenuItem = System.Windows.Controls.MenuItem;
using UiButton = Wpf.Ui.Controls.Button;

namespace Portico.Windows.Dialogs;

internal sealed record VaultDialogSecretItem(string Id, string Name, string Kind);

/// <summary>
/// Builds native Fluent 2 <see cref="CardControl"/> rows for <see cref="VaultContent"/>
/// following Phase 2 visual restraint: at most one lightweight ghost button per row,
/// hover-revealed subtle delete icon, neutral kind pill, and full ContextMenu parity.
/// </summary>
internal static class VaultDialogRowBuilder
{
    public static Card BuildEmptyNotice(string message)
    {
        var tb = FleetUiPrimitives.CreateCaptionText(message, muted: true);
        tb.TextWrapping = TextWrapping.Wrap;
        tb.HorizontalAlignment = HorizontalAlignment.Center;
        tb.Margin = new Thickness(6, 12, 6, 12);

        var card = new Card
        {
            Padding = new Thickness(14, 10, 14, 10),
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Content = tb
        };
        card.SetResourceReference(FrameworkElement.StyleProperty, "FluentSurfaceCard");
        return card;
    }

    public static CardControl BuildSecretRow(
        VaultDialogSecretItem item,
        Action<VaultDialogSecretItem>? onReveal,
        Action<VaultDialogSecretItem>? onDelete)
    {
        bool isSshKey = !string.Equals(item.Kind, "password", StringComparison.OrdinalIgnoreCase);
        string kindLabel = isSshKey ? "SSH 私钥" : "登录密码";

        var headerGrid = new Grid { Margin = new Thickness(0, 0, 10, 0) };

        var rowLine = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Center
        };
        rowLine.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        rowLine.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var nameText = FleetUiPrimitives.CreateBodyStrongText(item.Name);
        nameText.TextTrimming = TextTrimming.CharacterEllipsis;
        Grid.SetColumn(nameText, 0);
        rowLine.Children.Add(nameText);

        var kindTag = FleetUiPrimitives.CreateSubtleTag(
            kindLabel,
            bgKey: "QuietTierBgBrush",
            fgKey: "TextFillColorSecondaryBrush",
            bold: false,
            borderBrushKey: "QuietTierBorderBrush");
        Grid.SetColumn(kindTag, 1);
        rowLine.Children.Add(kindTag);

        headerGrid.Children.Add(rowLine);

        // Single persistent lightweight ghost action (<= 1 button per row)
        var btnReveal = new UiButton
        {
            Content = "查看",
            Appearance = ControlAppearance.Transparent,
            BorderThickness = new Thickness(0),
            Icon = new SymbolIcon(SymbolRegular.Eye20) { FontSize = 14 },
            Padding = new Thickness(10, 4, 10, 4),
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center
        };
        AutomationProperties.SetAutomationId(btnReveal, $"VaultDlgRevealBtn_{item.Id}");
        if (onReveal is not null)
        {
            btnReveal.Click += (_, e) =>
            {
                e.Handled = true;
                onReveal(item);
            };
        }

        var card = new CardControl
        {
            Icon = new SymbolIcon(isSshKey ? SymbolRegular.Key20 : SymbolRegular.LockClosed20) { FontSize = 16 },
            Header = headerGrid,
            Content = btnReveal,
            MinHeight = 52,
            Padding = new Thickness(12, 8, 12, 8),
            CornerRadius = new CornerRadius(6),
            Margin = new Thickness(0, 0, 0, 4),
            ContextMenu = BuildContextMenu(item, onReveal, onDelete)
        };
        AutomationProperties.SetAutomationId(card, $"VaultDlgSecretRow_{item.Id}");

        // Hover-revealed subtle destructive delete icon
        var hoverTools = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };
        var btnDel = FleetUiPrimitives.CreateSubtleIconButton(SymbolRegular.Delete20, "删除凭据");
        btnDel.SetResourceReference(Control.ForegroundProperty, "StatusDangerBrush");
        AutomationProperties.SetAutomationId(btnDel, $"VaultDlgDeleteBtn_{item.Id}");
        if (onDelete is not null)
        {
            btnDel.Click += (_, e) =>
            {
                e.Handled = true;
                onDelete(item);
            };
        }
        hoverTools.Children.Add(btnDel);

        var overlay = FleetUiPrimitives.CreateCardHeaderOverlay(card, hoverTools);
        overlay.VerticalAlignment = VerticalAlignment.Center;
        headerGrid.Children.Add(overlay);

        return card;
    }

    private static ContextMenu BuildContextMenu(
        VaultDialogSecretItem item,
        Action<VaultDialogSecretItem>? onReveal,
        Action<VaultDialogSecretItem>? onDelete)
    {
        var menu = new ContextMenu();

        var miReveal = new MenuItem { Header = "安全解密查看…" };
        if (onReveal is not null)
            miReveal.Click += (_, _) => onReveal(item);
        menu.Items.Add(miReveal);

        menu.Items.Add(new Separator());

        var miDelete = new MenuItem { Header = "删除凭据" };
        miDelete.SetResourceReference(Control.ForegroundProperty, "StatusDangerBrush");
        if (onDelete is not null)
            miDelete.Click += (_, _) => onDelete(item);
        menu.Items.Add(miDelete);

        return menu;
    }
}
