using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Portico.Windows.Controls;
using Portico.Windows.Models;
using Portico.Windows.Themes;
using Portico.Windows.Views;
using TextBlock = System.Windows.Controls.TextBlock;
using UiTextBox = Wpf.Ui.Controls.TextBox;

namespace Portico.Windows.Tests;

internal static class ControlsDynamicBrushAndPhase2PurityTests
{
    public static void RunOnSta(Application app, Action<bool, string> assert)
    {
        ThemeManager.Apply(AppThemeMode.Light, app);
        try
        {
            VerifyHostContextMenuDynamicBrushes(app, assert);
            VerifyOsBadgeUsesOfficialPrimaryBrush(app, assert);
            VerifySecurityPolicyAllowPillsAreQuiet(app, assert);
            VerifyTunnelsInputsUseTabularUiSans(app, assert);
        }
        finally
        {
            ThemeManager.Apply(AppThemeMode.Light, app);
        }
    }

    private static void VerifyHostContextMenuDynamicBrushes(Application app, Action<bool, string> assert)
    {
        var lightPrimary = ResolveColor(app, "TextFillColorPrimaryBrush");
        var lightSecondary = ResolveColor(app, "TextFillColorSecondaryBrush");
        var lightDanger = ResolveColor(app, "StatusDangerBrush");

        var host = new HostItem { Id = "h-1", Name = "prod-api", Username = "ops", Tier = HostTierHelper.Prod };
        var target = new HostItem { Id = "h-2", Name = "stg-web", Username = "ops", Tier = HostTierHelper.Staging };
        var callbacks = new HostMenuCallbacks
        {
            OpenTerminal = _ => { },
            OpenExternalTerminal = _ => { },
            OpenFiles = _ => { },
            OpenTunnels = _ => { },
            CopySshCommand = _ => { },
            CopyAddress = _ => { },
            ProbeHost = _ => { },
            OpenAuth = _ => { },
            EnrollKey = _ => { },
            EditHost = _ => { },
            ChangeTier = (_, _) => { },
            GetAllHosts = () => [host, target],
            MergeIntoHost = (_, _) => { },
            DeleteHost = _ => { }
        };

        var scope = new Border { Width = 40, Height = 20 };
        var menu = HostContextMenuFactory.Build(scope, host, callbacks);
        scope.ContextMenu = menu;
        menu.PlacementTarget = scope;

        // Public MakeItem signature remains backwards compatible for existing callers.
        var compatItem = HostContextMenuFactory.MakeItem("Compat", "Terminal", Brushes.Gray, () => { }, shortcut: "Ctrl+T", textBrush: Brushes.Black);
        assert(compatItem.Header?.ToString() == "Compat" && compatItem.InputGestureText == "Ctrl+T" && compatItem.Icon is CrispIcon,
            "HostContextMenuFactory.MakeItem public signature must remain compatible");

        var win = CreateOffscreenWindow(scope);
        try
        {
            win.Show();
            menu.IsOpen = true;
            FlushLayout(win);

            var allItems = CollectMenuItems(menu);
            assert(allItems.Count >= 14, $"Expected full context menu tree including tier and merge submenus, got {allItems.Count}");

            var deleteItem = allItems.Single(mi => mi.Header?.ToString() == "删除主机");
            var topLevelRegular = menu.Items.OfType<MenuItem>().Where(mi => !ReferenceEquals(mi, deleteItem)).ToList();
            var submenus = topLevelRegular.Where(mi => mi.Items.Count > 0).ToList();
            assert(submenus.Count == 2, $"Expected tier and merge submenus, got {submenus.Count}");

            assert(menu.ReadLocalValue(Control.ForegroundProperty) is not SolidColorBrush,
                "ContextMenu.Foreground must use DynamicResource rather than a static brush");

            foreach (var mi in allItems.Where(mi => !ReferenceEquals(mi, deleteItem)))
            {
                assert(mi.ReadLocalValue(Control.ForegroundProperty) is not SolidColorBrush,
                    $"MenuItem '{mi.Header}' must bind Foreground via SetResourceReference");
                if (mi.Icon is CrispIcon icon)
                {
                    assert(icon.ReadLocalValue(Control.ForegroundProperty) is not SolidColorBrush,
                        $"MenuItem '{mi.Header}' CrispIcon must bind Foreground via SetResourceReference");
                }
            }

            AssertMenuColors(topLevelRegular, submenus, deleteItem, lightPrimary, lightSecondary, lightDanger, "Light", win, assert);

            ThemeManager.Apply(AppThemeMode.Dark, app);
            FlushLayout(win);

            var darkPrimary = ResolveColor(app, "TextFillColorPrimaryBrush");
            var darkSecondary = ResolveColor(app, "TextFillColorSecondaryBrush");
            var darkDanger = ResolveColor(app, "StatusDangerBrush");
            assert(darkPrimary != lightPrimary && darkSecondary != lightSecondary && darkDanger != lightDanger,
                "Theme text/danger brushes must differ between Light and Dark modes");

            assert(deleteItem.ReadLocalValue(Control.ForegroundProperty) is not SolidColorBrush,
                "Delete MenuItem must bind Foreground via SetResourceReference");
            if (deleteItem.Icon is CrispIcon darkDelIcon)
            {
                assert(darkDelIcon.ReadLocalValue(Control.ForegroundProperty) is not SolidColorBrush,
                    "Delete MenuItem CrispIcon must bind Foreground via SetResourceReference");
            }

            AssertMenuColors(topLevelRegular, submenus, deleteItem, darkPrimary, darkSecondary, darkDanger, "Dark", win, assert);
        }
        finally
        {
            menu.IsOpen = false;
            win.Close();
            ThemeManager.Apply(AppThemeMode.Light, app);
        }
    }

    private static void VerifyOsBadgeUsesOfficialPrimaryBrush(Application app, Action<bool, string> assert)
    {
        var filledBadge = (Border)OsBadgeFactory.Create("macOS", 16);
        var strokedBadge = (Border)OsBadgeFactory.Create("linux", 16);
        var filledPath = (Path)filledBadge.Child;
        var strokedPath = (Path)strokedBadge.Child;

        var panel = new StackPanel();
        panel.Children.Add(filledBadge);
        panel.Children.Add(strokedBadge);

        var win = CreateOffscreenWindow(panel);
        try
        {
            win.Show();
            FlushLayout(win);

            var lightPrimary = ResolveColor(app, "TextFillColorPrimaryBrush");
            assert(filledPath.ReadLocalValue(Shape.FillProperty) is not SolidColorBrush
                   && (filledPath.Fill as SolidColorBrush)?.Color == lightPrimary,
                "Filled neutral OS badge must track TextFillColorPrimaryBrush in Light mode");
            assert(strokedPath.ReadLocalValue(Shape.StrokeProperty) is not SolidColorBrush
                   && (strokedPath.Stroke as SolidColorBrush)?.Color == lightPrimary,
                "Stroked neutral OS badge must track TextFillColorPrimaryBrush in Light mode");

            ThemeManager.Apply(AppThemeMode.Dark, app);
            FlushLayout(win);

            var darkPrimary = ResolveColor(app, "TextFillColorPrimaryBrush");
            assert((filledPath.Fill as SolidColorBrush)?.Color == darkPrimary
                   && (strokedPath.Stroke as SolidColorBrush)?.Color == darkPrimary,
                "Neutral OS badges must update live to Dark TextFillColorPrimaryBrush");
        }
        finally
        {
            win.Close();
            ThemeManager.Apply(AppThemeMode.Light, app);
        }
    }

    private static void VerifySecurityPolicyAllowPillsAreQuiet(Application app, Action<bool, string> assert)
    {
        var lightOnlineBg = ResolveColor(app, "StatusOnlineBgBrush");
        var lightQuietBg = ResolveColor(app, "QuietTierBgBrush");
        var lightSecondary = ResolveColor(app, "TextFillColorSecondaryBrush");
        var lightWarnBg = ResolveColor(app, "StatusWarnBgBrush");
        var lightDangerBg = ResolveColor(app, "StatusDangerBgBrush");

        var pillAuto = new Border();
        var lblAuto = new TextBlock();
        pillAuto.Child = lblAuto;
        HostSecurityPolicyRowBuilder.ApplyPermissionPill(pillAuto, lblAuto, "自动放行");

        var pillScoped = new Border();
        var lblScoped = new TextBlock();
        pillScoped.Child = lblScoped;
        HostSecurityPolicyRowBuilder.ApplyPermissionPill(pillScoped, lblScoped, "允许范围内自动");

        var pillAsk = new Border();
        var lblAsk = new TextBlock();
        pillAsk.Child = lblAsk;
        HostSecurityPolicyRowBuilder.ApplyPermissionPill(pillAsk, lblAsk, "弹窗审批");

        var pillDeny = new Border();
        var lblDeny = new TextBlock();
        pillDeny.Child = lblDeny;
        HostSecurityPolicyRowBuilder.ApplyPermissionPill(pillDeny, lblDeny, "拒绝高危");

        var allowRule = new PolicyRuleItem
        {
            Id = "allow-1",
            Pattern = "ls -la",
            Effect = PolicyEffectHelper.Allow,
            Scope = PolicyScopeModel.ForHost("prod-api"),
            Reason = "只读巡检"
        };
        var ruleCard = HostSecurityPolicyRowBuilder.BuildRuleRowCard(allowRule, () => { });

        var panel = new StackPanel();
        panel.Children.Add(pillAuto);
        panel.Children.Add(pillScoped);
        panel.Children.Add(pillAsk);
        panel.Children.Add(pillDeny);
        panel.Children.Add(ruleCard);

        var win = CreateOffscreenWindow(panel);
        try
        {
            win.Show();
            FlushLayout(win);

            foreach (var (name, pill, lbl) in new[] { ("自动放行", pillAuto, lblAuto), ("允许范围内自动", pillScoped, lblScoped) })
            {
                var bg = (pill.Background as SolidColorBrush)?.Color;
                var fg = (lbl.Foreground as SolidColorBrush)?.Color;
                assert(bg != lightOnlineBg && bg == lightQuietBg,
                    $"Permission pill '{name}' must use QuietTierBgBrush rather than StatusOnlineBgBrush");
                assert(fg == lightSecondary,
                    $"Permission pill '{name}' foreground must use muted TextFillColorSecondaryBrush");
            }

            assert((pillAsk.Background as SolidColorBrush)?.Color == lightWarnBg,
                "Ask permission pill must keep StatusWarnBgBrush for real approval alerts");
            assert((pillDeny.Background as SolidColorBrush)?.Color == lightDangerBg,
                "Deny permission pill must keep StatusDangerBgBrush for real danger alerts");

            var allowBadge = FindParentBorderWithText(ruleCard, "自动放行");
            assert(allowBadge is not null, "Allow rule card must contain '自动放行' badge Border");
            var allowBadgeBg = (allowBadge!.Background as SolidColorBrush)?.Color;
            var allowBadgeLabel = FindChildTextBlock(allowBadge, "自动放行")!;
            assert(allowBadgeBg != lightOnlineBg && allowBadgeBg == lightQuietBg,
                "PolicyRule Allow badge must use QuietTierBgBrush rather than StatusOnlineBgBrush");
            assert((allowBadgeLabel.Foreground as SolidColorBrush)?.Color == lightSecondary,
                "PolicyRule Allow badge foreground must use muted TextFillColorSecondaryBrush");

            ThemeManager.Apply(AppThemeMode.Dark, app);
            FlushLayout(win);

            var darkOnlineBg = ResolveColor(app, "StatusOnlineBgBrush");
            var darkQuietBg = ResolveColor(app, "QuietTierBgBrush");
            var darkSecondary = ResolveColor(app, "TextFillColorSecondaryBrush");
            assert((pillAuto.Background as SolidColorBrush)?.Color == darkQuietBg
                   && (pillAuto.Background as SolidColorBrush)?.Color != darkOnlineBg
                   && (lblAuto.Foreground as SolidColorBrush)?.Color == darkSecondary,
                "Permission pill must dynamically switch to Dark QuietTierBgBrush and TextFillColorSecondaryBrush");
            assert((allowBadge.Background as SolidColorBrush)?.Color == darkQuietBg
                   && (allowBadge.Background as SolidColorBrush)?.Color != darkOnlineBg,
                "PolicyRule Allow badge must dynamically switch to Dark QuietTierBgBrush");
        }
        finally
        {
            win.Close();
            ThemeManager.Apply(AppThemeMode.Light, app);
        }
    }

    private static void VerifyTunnelsInputsUseTabularUiSans(Application app, Action<bool, string> assert)
    {
        var view = new TunnelsView { Width = 1080, Height = 720 };
        var win = CreateOffscreenWindow(view, 1080, 720);
        try
        {
            win.Show();
            FlushLayout(win);

            foreach (string boxName in new[] { "LocalPortBox", "RemoteHostBox", "RemotePortBox" })
            {
                var box = view.FindName(boxName) as UiTextBox;
                assert(box is not null, $"TunnelsView must contain TextBox '{boxName}'");
                string fontSource = box!.FontFamily?.Source ?? "";
                assert(box.ReadLocalValue(Control.FontFamilyProperty) == DependencyProperty.UnsetValue,
                    $"TunnelsView.{boxName} must not set a local MonoFont override");
                assert(!fontSource.Contains("Cascadia Mono", StringComparison.OrdinalIgnoreCase)
                       && !fontSource.Contains("Consolas", StringComparison.OrdinalIgnoreCase),
                    $"TunnelsView.{boxName} must inherit UiFont instead of MonoFont (got '{fontSource}')");
                assert(Typography.GetNumeralAlignment(box) == FontNumeralAlignment.Tabular,
                    $"TunnelsView.{boxName} must preserve Typography.NumeralAlignment=Tabular");
            }
        }
        finally
        {
            win.Close();
        }
    }

    private static Color ResolveColor(Application app, string key)
        => ((SolidColorBrush)app.FindResource(key)).Color;

    private static Window CreateOffscreenWindow(UIElement content, double width = 420, double height = 320) => new()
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

    private static void FlushLayout(Window win)
    {
        win.UpdateLayout();
        win.Dispatcher.Invoke(() => { }, DispatcherPriority.Background);
        win.UpdateLayout();
    }

    private static void AssertMenuColors(
        List<MenuItem> topLevelRegular,
        List<MenuItem> submenus,
        MenuItem deleteItem,
        Color primary,
        Color secondary,
        Color danger,
        string mode,
        Window win,
        Action<bool, string> assert)
    {
        foreach (var mi in topLevelRegular)
        {
            assert((mi.Foreground as SolidColorBrush)?.Color == primary,
                $"{mode} MenuItem '{mi.Header}' Foreground must match TextFillColorPrimaryBrush");
            if (mi.Icon is CrispIcon icon)
            {
                assert((icon.Foreground as SolidColorBrush)?.Color == secondary,
                    $"{mode} MenuItem '{mi.Header}' icon must match TextFillColorSecondaryBrush");
            }
        }

        foreach (var submenu in submenus)
        {
            submenu.IsSubmenuOpen = true;
            FlushLayout(win);
            try
            {
                foreach (var sub in submenu.Items.OfType<MenuItem>())
                {
                    assert((sub.Foreground as SolidColorBrush)?.Color == primary,
                        $"{mode} SubMenuItem '{sub.Header}' Foreground must match TextFillColorPrimaryBrush");
                }
            }
            finally
            {
                submenu.IsSubmenuOpen = false;
            }
        }

        assert((deleteItem.Foreground as SolidColorBrush)?.Color == danger,
            $"{mode} Delete MenuItem Foreground must match StatusDangerBrush");
        if (deleteItem.Icon is CrispIcon delIcon)
        {
            assert((delIcon.Foreground as SolidColorBrush)?.Color == danger,
                $"{mode} Delete MenuItem icon must match StatusDangerBrush");
        }
    }

    private static List<MenuItem> CollectMenuItems(ItemsControl root)
    {
        var result = new List<MenuItem>();
        foreach (object item in root.Items)
        {
            if (item is not MenuItem mi) continue;
            result.Add(mi);
            result.AddRange(CollectMenuItems(mi));
        }
        return result;
    }

    private static Border? FindParentBorderWithText(DependencyObject root, string text)
    {
        var q = new Queue<DependencyObject>();
        q.Enqueue(root);
        while (q.Count > 0)
        {
            var cur = q.Dequeue();
            if (cur is Border b && FindChildTextBlock(b, text) is not null)
            {
                bool hasCloserBorder = false;
                if (b.Child is DependencyObject child && FindParentBorderWithText(child, text) is not null)
                    hasCloserBorder = true;
                if (!hasCloserBorder)
                    return b;
            }
            int count = VisualTreeHelper.GetChildrenCount(cur);
            for (int i = 0; i < count; i++)
                q.Enqueue(VisualTreeHelper.GetChild(cur, i));
        }
        return null;
    }

    private static TextBlock? FindChildTextBlock(DependencyObject root, string text)
    {
        var q = new Queue<DependencyObject>();
        q.Enqueue(root);
        while (q.Count > 0)
        {
            var cur = q.Dequeue();
            if (cur is TextBlock tb && tb.Text == text)
                return tb;
            int count = VisualTreeHelper.GetChildrenCount(cur);
            for (int i = 0; i < count; i++)
                q.Enqueue(VisualTreeHelper.GetChild(cur, i));
        }
        return null;
    }
}
