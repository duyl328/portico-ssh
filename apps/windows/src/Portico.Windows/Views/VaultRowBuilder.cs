using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Wpf.Ui.Controls;
using MenuItem = System.Windows.Controls.MenuItem;
using TextBlock = System.Windows.Controls.TextBlock;
using UiButton = Wpf.Ui.Controls.Button;

namespace Portico.Windows.Views;

internal sealed record VaultSecretRow(
    string Id,
    string Name,
    string Kind,
    string? PublicKey,
    string? Fingerprint,
    string? CreatedAt = null);

internal sealed record VaultRowCallbacks(
    Action<VaultSecretRow> OnOpenDetail,
    Action<VaultSecretRow> OnCopyPublicKey,
    Action<VaultSecretRow> OnRevealAndCopy,
    Action<VaultSecretRow> OnDelete);

/// <summary>
/// Builds native Fluent 2 independent 60px <see cref="CardControl"/> row cards for
/// <see cref="VaultView"/> with hover-revealed secondary actions, a single persistent
/// lightweight ghost CTA, and strict typography (MonoFont exclusively for SHA256
/// fingerprints and SSH public keys; FluentTabular*Style for counts and dates).
/// </summary>
internal static class VaultRowBuilder
{
    public static Card BuildEmptyCard(string message)
    {
        var tb = FleetUiPrimitives.CreateCaptionText(message, muted: true);
        tb.TextWrapping = TextWrapping.Wrap;
        tb.HorizontalAlignment = HorizontalAlignment.Center;
        tb.Margin = new Thickness(8, 14, 8, 14);
        var card = new Card
        {
            Padding = new Thickness(16, 12, 16, 12),
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Content = tb
        };
        card.SetResourceReference(FrameworkElement.StyleProperty, "FluentSurfaceCard");
        return card;
    }

    public static CardControl BuildSecretCard(VaultSecretRow item, VaultRowCallbacks cb)
    {
        bool isSshKey = string.Equals(item.Kind, "ssh_private_key", StringComparison.OrdinalIgnoreCase);
        bool hasPubKey = !string.IsNullOrWhiteSpace(item.PublicKey);
        bool hasFingerprint = !string.IsNullOrWhiteSpace(item.Fingerprint);

        var headerGrid = new Grid { Margin = new Thickness(0, 0, 12, 0) };
        var leftStack = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            Background = Brushes.Transparent
        };
        if (isSshKey)
        {
            leftStack.Cursor = Cursors.Hand;
            leftStack.ToolTip = "点击查看公钥详情或一键部署到主机";
            leftStack.MouseLeftButtonUp += (_, _) => cb.OnOpenDetail(item);
        }

        // Constrained Grid (Star / Auto) so long key names trigger CharacterEllipsis
        // without clipping trailing kind tag or created-at timestamp.
        var topLine = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Center
        };
        topLine.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        topLine.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var nameBlock = FleetUiPrimitives.CreateBodyStrongText(item.Name);
        nameBlock.TextTrimming = TextTrimming.CharacterEllipsis;
        Grid.SetColumn(nameBlock, 0);
        topLine.Children.Add(nameBlock);

        var trailingMeta = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };
        trailingMeta.Children.Add(FleetUiPrimitives.CreateSubtleTag(
            isSshKey ? "SSH 密钥" : "登录密码",
            bgKey: "QuietTierBgBrush",
            fgKey: "TextFillColorSecondaryBrush",
            bold: false,
            borderBrushKey: "QuietTierBorderBrush"));

        if (!string.IsNullOrWhiteSpace(item.CreatedAt))
        {
            var dateTxt = FleetUiPrimitives.CreateCaptionText(item.CreatedAt!, muted: true, tabular: true);
            dateTxt.Margin = new Thickness(8, 0, 0, 0);
            trailingMeta.Children.Add(dateTxt);
        }

        Grid.SetColumn(trailingMeta, 1);
        topLine.Children.Add(trailingMeta);
        leftStack.Children.Add(topLine);

        // Secondary line: MonoFont strictly for SHA256 fingerprint or SSH public key text;
        // regular muted UI caption for non-key password entries.
        TextBlock subBlock;
        if (hasFingerprint || hasPubKey)
        {
            string monoDisplay = hasFingerprint && hasPubKey
                ? $"{item.Fingerprint}  ·  {item.PublicKey}"
                : (hasFingerprint ? item.Fingerprint! : item.PublicKey!);
            subBlock = FleetUiPrimitives.CreateCaptionText(monoDisplay, mono: true, muted: false);
            subBlock.ToolTip = hasFingerprint && hasPubKey
                ? $"{item.Fingerprint}\n{item.PublicKey}"
                : monoDisplay;
        }
        else
        {
            subBlock = FleetUiPrimitives.CreateCaptionText(
                "已加密存储于本地 Vault（点击右侧或悬停安全查看）",
                mono: false,
                muted: true);
        }
        subBlock.TextTrimming = TextTrimming.CharacterEllipsis;
        subBlock.Margin = new Thickness(0, 2, 0, 0);
        leftStack.Children.Add(subBlock);

        headerGrid.Children.Add(leftStack);

        // Single persistent lightweight ghost CTA on the right (<= 1 button per row)
        var primaryBtn = new UiButton
        {
            Content = isSshKey ? "详情 / 部署" : "安全查看",
            Appearance = ControlAppearance.Transparent,
            BorderThickness = new Thickness(0),
            Icon = new SymbolIcon(isSshKey ? SymbolRegular.Key20 : SymbolRegular.Eye20) { FontSize = 14 },
            Padding = new Thickness(10, 4, 10, 4),
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center
        };
        AutomationProperties.SetAutomationId(primaryBtn, $"VaultRowPrimaryBtn_{item.Id}");
        primaryBtn.Click += (_, e) =>
        {
            e.Handled = true;
            if (isSshKey) cb.OnOpenDetail(item);
            else cb.OnRevealAndCopy(item);
        };

        var card = new CardControl
        {
            Icon = new SymbolIcon(isSshKey ? SymbolRegular.Key20 : SymbolRegular.LockClosed20) { FontSize = 18 },
            Header = headerGrid,
            Content = primaryBtn,
            MinHeight = 60,
            Padding = new Thickness(14, 10, 14, 10),
            CornerRadius = new CornerRadius(6),
            Margin = new Thickness(0, 0, 0, 4),
            ContextMenu = BuildContextMenu(item, isSshKey, hasPubKey, cb)
        };
        AutomationProperties.SetAutomationId(card, $"VaultSecretCard_{item.Id}");

        // Zero-footprint floating hover overlay for Copy Public Key / Safe Reveal / Delete
        var hoverTools = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };

        if (hasPubKey)
        {
            var btnCopy = FleetUiPrimitives.CreateSubtleIconButton(SymbolRegular.Copy16, "复制公钥");
            AutomationProperties.SetAutomationId(btnCopy, $"VaultRowCopyPubBtn_{item.Id}");
            btnCopy.Click += (_, e) => { e.Handled = true; cb.OnCopyPublicKey(item); };
            hoverTools.Children.Add(btnCopy);
        }

        if (isSshKey)
        {
            var btnReveal = FleetUiPrimitives.CreateSubtleIconButton(SymbolRegular.Eye20, "安全查看并复制凭据");
            AutomationProperties.SetAutomationId(btnReveal, $"VaultRowRevealBtn_{item.Id}");
            btnReveal.Click += (_, e) => { e.Handled = true; cb.OnRevealAndCopy(item); };
            hoverTools.Children.Add(btnReveal);
        }

        var btnDel = FleetUiPrimitives.CreateSubtleIconButton(SymbolRegular.Delete20, "删除托管凭据");
        btnDel.SetResourceReference(Control.ForegroundProperty, "StatusDangerBrush");
        AutomationProperties.SetAutomationId(btnDel, $"VaultRowDeleteBtn_{item.Id}");
        btnDel.Click += (_, e) => { e.Handled = true; cb.OnDelete(item); };
        hoverTools.Children.Add(btnDel);

        var overlay = FleetUiPrimitives.CreateCardHeaderOverlay(card, hoverTools);
        overlay.VerticalAlignment = VerticalAlignment.Center;
        AutomationProperties.SetAutomationId(overlay, $"VaultRowHoverOverlay_{item.Id}");
        headerGrid.Children.Add(overlay);

        return card;
    }

    private static ContextMenu BuildContextMenu(
        VaultSecretRow item,
        bool isSshKey,
        bool hasPubKey,
        VaultRowCallbacks cb)
    {
        var menu = new ContextMenu();
        if (isSshKey)
            AddMenuItem(menu, "详情 / 部署到主机…", () => cb.OnOpenDetail(item));
        if (hasPubKey)
            AddMenuItem(menu, "复制公钥", () => cb.OnCopyPublicKey(item));
        AddMenuItem(menu, "安全查看并复制凭据", () => cb.OnRevealAndCopy(item));
        menu.Items.Add(new Separator());
        AddMenuItem(menu, "删除托管凭据", () => cb.OnDelete(item), danger: true);
        return menu;
    }

    private static void AddMenuItem(ContextMenu menu, string header, Action onClick, bool danger = false)
    {
        var mi = new MenuItem { Header = header };
        if (danger) mi.SetResourceReference(Control.ForegroundProperty, "StatusDangerBrush");
        mi.Click += (_, _) => onClick();
        menu.Items.Add(mi);
    }
}
