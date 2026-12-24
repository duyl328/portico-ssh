using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using System.Windows.Threading;
using Portico.Windows.Views;
using Wpf.Ui.Controls;

namespace Portico.Windows.Tests;

/// <summary>
/// STA UI Automation regression suite for M1-GAP-1-2:
/// 1) 920px minimum window width with visible ApprovalPill: TitleSearchBox never overlaps Brand or ApprovalPill.
/// 2) TitleSearchBox placeholder vs SearchShortcutHint (Ctrl+K) clearance &amp; auto-hide on query input.
/// 3) Compact 48px (IsPaneOpen=False) vs Expanded 216px (IsPaneOpen=True) rail for NavContainers/NavAi/NavVault:
///    zero hardcoded fixed-width overflow and valid hit-testing targets.
/// </summary>
internal static class TitleBarAndCompactRailLayoutTests
{
    public static void RunOnSta(MainWindow win, Action<bool, string> assert)
    {
        VerifyNarrowTitleBarNoOverlap(win, assert);
        VerifySearchShortcutHintClearanceAndAutoHide(win, assert);
        VerifyCompactAndExpandedNavRailLayout(win, assert);
    }

    private static void VerifyNarrowTitleBarNoOverlap(MainWindow win, Action<bool, string> assert)
    {
        var titleBar = win.FindName("RootTitleBar") as TitleBar;
        var brandHeader = win.FindName("TitleHeaderPanel") as FrameworkElement;
        var searchContainer = win.FindName("TitleSearchContainer") as FrameworkElement;
        var searchBox = win.FindName("TitleSearchBox") as AutoSuggestBox;
        var trailingPanel = win.FindName("TitleTrailingPanel") as FrameworkElement;
        var approvalPill = win.FindName("ApprovalPill") as FrameworkElement;
        var txtApprovalPill = win.FindName("TxtApprovalPill") as System.Windows.Controls.TextBlock;

        assert(titleBar is not null && brandHeader is not null && searchContainer is not null
            && searchBox is not null && trailingPanel is not null && approvalPill is not null && txtApprovalPill is not null,
            "TitleBar, TitleHeaderPanel, TitleSearchContainer, TitleSearchBox, TitleTrailingPanel, and ApprovalPill must exist");

        assert(IsDescendantOf(searchBox!, titleBar!),
            "TitleSearchBox must be hosted inside RootTitleBar.CenterContent rather than overlaid above TitleBar");
        assert(Panel.GetZIndex(searchContainer!) == 0,
            $"TitleSearchContainer must not use Panel.ZIndex overlay (got {Panel.GetZIndex(searchContainer!)})");

        double prevWidth = win.Width;
        Visibility prevApprovalVis = approvalPill!.Visibility;
        string prevApprovalText = txtApprovalPill!.Text;
        try
        {
            win.Width = win.MinWidth; // 920px minimum width
            approvalPill.Visibility = Visibility.Visible;
            txtApprovalPill.Text = "待审批 AI (12)";
            FlushDispatcher(win);

            assert(Math.Abs(win.ActualWidth - 920.0) <= 1.0,
                $"Window must lay out at MinWidth=920 (actual={win.ActualWidth:F1})");
            assert(approvalPill.ActualWidth > 40 && approvalPill.ActualHeight > 14,
                $"ApprovalPill must have valid visible bounds at 920px (got {approvalPill.ActualWidth:F1}x{approvalPill.ActualHeight:F1})");
            assert(searchBox!.ActualWidth >= 180 && searchBox.ActualHeight >= 28,
                $"TitleSearchBox must remain usable at 920px (got {searchBox.ActualWidth:F1}x{searchBox.ActualHeight:F1})");

            Rect brandRect = GetBoundsInWindow(brandHeader!, win);
            Rect searchRect = GetBoundsInWindow(searchBox, win);
            Rect approvalRect = GetBoundsInWindow(approvalPill, win);
            Rect trailingRect = GetBoundsInWindow(trailingPanel!, win);

            assert(!searchRect.IntersectsWith(brandRect) && searchRect.Left >= brandRect.Right + 4.0,
                $"At 920px, TitleSearchBox ({searchRect}) must not intersect left brand area ({brandRect})");
            assert(!searchRect.IntersectsWith(approvalRect) && searchRect.Right <= approvalRect.Left - 4.0,
                $"At 920px, TitleSearchBox ({searchRect}) must not overlap ApprovalPill ({approvalRect})");
            assert(!searchRect.IntersectsWith(trailingRect) && searchRect.Right <= trailingRect.Left - 4.0,
                $"At 920px, TitleSearchBox ({searchRect}) must not overlap TitleBar trailing actions ({trailingRect})");

            // Real WPF InputHitTest (exact mouse routing path: honors Visibility, IsHitTestVisible, and Z-order)
            Point approvalCenter = new(approvalRect.Left + approvalRect.Width / 2.0, approvalRect.Top + approvalRect.Height / 2.0);
            var approvalHit = win.InputHitTest(approvalCenter) as DependencyObject;
            assert(approvalHit is not null && IsDescendantOf(approvalHit, approvalPill),
                $"InputHitTest on ApprovalPill at {approvalCenter} must hit ApprovalPill, not {DescribeVisualPath(approvalHit)}");

            Point searchCenter = new(searchRect.Left + searchRect.Width / 2.0, searchRect.Top + searchRect.Height / 2.0);
            var searchHit = win.InputHitTest(searchCenter) as DependencyObject;
            assert(searchHit is not null && IsDescendantOf(searchHit, searchBox),
                $"InputHitTest on TitleSearchBox at {searchCenter} must hit TitleSearchBox, not {DescribeVisualPath(searchHit)}");
        }
        finally
        {
            approvalPill.Visibility = prevApprovalVis;
            txtApprovalPill.Text = prevApprovalText;
            win.Width = prevWidth;
            FlushDispatcher(win);
        }
    }

    private static void VerifySearchShortcutHintClearanceAndAutoHide(MainWindow win, Action<bool, string> assert)
    {
        var searchBox = win.FindName("TitleSearchBox") as AutoSuggestBox;
        var shortcutHint = win.FindName("SearchShortcutHint") as Border;
        assert(searchBox is not null && shortcutHint is not null, "TitleSearchBox and SearchShortcutHint must exist");

        double prevWidth = win.Width;
        try
        {
            foreach (double testWidth in new[] { 920.0, 1280.0 })
            {
                win.Width = testWidth;
                searchBox!.Text = string.Empty;
                FlushDispatcher(win);
                win.SyncSearchBoxHintClearance();
                FlushDispatcher(win);

                assert(shortcutHint!.Visibility == Visibility.Visible && shortcutHint.ActualWidth > 20,
                    $"SearchShortcutHint must be visible when TitleSearchBox is empty at width={testWidth}");

                var innerTextBox = searchBox.Template?.FindName("PART_TextBox", searchBox) as System.Windows.Controls.TextBox;
                assert(innerTextBox is not null, "TitleSearchBox template must expose PART_TextBox");
                innerTextBox!.ApplyTemplate();

                var placeholder = innerTextBox.Template?.FindName("PlaceholderTextBox", innerTextBox) as System.Windows.Controls.TextBlock;
                assert(placeholder is not null && placeholder.Visibility == Visibility.Visible,
                    "PART_TextBox must display PlaceholderTextBox when query is empty");

                Rect searchRect = GetBoundsInWindow(searchBox, win);
                Rect hintRect = GetBoundsInWindow(shortcutHint, win);
                Rect placeholderRect = GetBoundsInWindow(placeholder!, win);

                assert(hintRect.Left > searchRect.Left && hintRect.Right < searchRect.Right,
                    $"SearchShortcutHint ({hintRect}) must stay inside TitleSearchBox ({searchRect})");
                assert(placeholderRect.Right <= hintRect.Left - 4.0,
                    $"PlaceholderTextBox layout right edge ({placeholderRect.Right:F1}) must leave >=4px clearance before SearchShortcutHint ({hintRect.Left:F1}) at width={testWidth}");

                double dpiScale = VisualTreeHelper.GetDpi(win).PixelsPerDip;
                var formatted = new FormattedText(
                    placeholder!.Text ?? string.Empty,
                    CultureInfo.CurrentUICulture,
                    FlowDirection.LeftToRight,
                    new Typeface(placeholder.FontFamily, placeholder.FontStyle, placeholder.FontWeight, placeholder.FontStretch),
                    placeholder.FontSize,
                    Brushes.Black,
                    dpiScale);
                double glyphRight = placeholderRect.Left + formatted.WidthIncludingTrailingWhitespace;
                assert(glyphRight <= hintRect.Left - 12.0,
                    $"Placeholder glyphs right edge ({glyphRight:F1}) must leave >=12px breathing room before Ctrl+K hint ({hintRect.Left:F1}) at width={testWidth}");

                if (innerTextBox.Template?.FindName("ControlIconRight", innerTextBox) is FrameworkElement iconRight
                    && iconRight.Visibility == Visibility.Visible && iconRight.ActualWidth > 0)
                {
                    Rect iconRect = GetBoundsInWindow(iconRight, win);
                    assert(hintRect.Right <= iconRect.Left - 2.0,
                        $"SearchShortcutHint ({hintRect.Right:F1}) must not collide with search icon ({iconRect.Left:F1})");
                }
            }

            // Entering a query must automatically hide Ctrl+K hint and restore normal inner right padding
            searchBox!.Text = "prod-api";
            FlushDispatcher(win);
            assert(shortcutHint!.Visibility == Visibility.Collapsed,
                "Typing a query into TitleSearchBox must automatically hide SearchShortcutHint");

            var tbAfterType = searchBox.Template?.FindName("PART_TextBox", searchBox) as System.Windows.Controls.TextBox;
            assert(tbAfterType is not null && tbAfterType.Padding.Right < 30.0,
                $"When SearchShortcutHint is hidden, PART_TextBox.Padding.Right must restore to normal (<30, got {tbAfterType?.Padding.Right:F1})");

            // Clearing query must bring Ctrl+K hint back cleanly
            searchBox.Text = string.Empty;
            FlushDispatcher(win);
            assert(shortcutHint.Visibility == Visibility.Visible,
                "Clearing TitleSearchBox text must restore SearchShortcutHint visibility");
        }
        finally
        {
            searchBox!.Text = string.Empty;
            win.Width = prevWidth;
            FlushDispatcher(win);
        }
    }

    private static void VerifyCompactAndExpandedNavRailLayout(MainWindow win, Action<bool, string> assert)
    {
        var nav = win.FindName("RootNavigation") as NavigationView;
        assert(nav is not null, "RootNavigation must exist");

        var navItems = new (string ItemName, string GridName)[]
        {
            ("NavContainers", "NavContainersContentGrid"),
            ("NavAi", "NavAiContentGrid"),
            ("NavVault", "NavVaultContentGrid")
        };

        // 1. Structural check: zero hardcoded fixed width (Width must be NaN / Auto)
        foreach (var (itemName, gridName) in navItems)
        {
            var item = win.FindName(itemName) as NavigationViewItem;
            var grid = win.FindName(gridName) as Grid;
            assert(item is not null && grid is not null, $"{itemName} and {gridName} must exist");
            assert(ReferenceEquals(item!.Content, grid), $"{itemName}.Content must be {gridName}");
            assert(double.IsNaN(grid!.Width),
                $"{itemName}.Content Grid must NOT hardcode fixed Width (got {grid.Width})");
        }

        // 2. Expanded 216px rail verification
        nav!.IsPaneOpen = true;
        var navContainers = (NavigationViewItem)win.FindName("NavContainers")!;
        PumpUntil(win, () => navContainers.ActualWidth >= 180.0, TimeSpan.FromSeconds(2));

        foreach (var (itemName, gridName) in navItems)
        {
            var item = (NavigationViewItem)win.FindName(itemName)!;
            var grid = (Grid)win.FindName(gridName)!;

            assert(item.ActualWidth >= 180.0 && item.ActualWidth <= 220.0 && item.ActualHeight >= 32.0,
                $"Expanded 216px '{itemName}' must fit open pane cleanly (got {item.ActualWidth:F1}x{item.ActualHeight:F1})");
            assert(grid.Visibility == Visibility.Visible && grid.ActualWidth > 80.0,
                $"Expanded '{itemName}' content grid must be Visible and stretched (actualWidth={grid.ActualWidth:F1})");

            Rect itemRect = GetBoundsInWindow(item, win);
            Rect gridRect = GetBoundsInWindow(grid, win);
            assert(gridRect.Left >= itemRect.Left + 32.0 && gridRect.Right <= itemRect.Right + 0.5,
                $"Expanded '{itemName}' content ({gridRect}) must stay strictly within item bounds ({itemRect})");

            AssertItemHitTestable(win, item, $"Expanded '{itemName}'", assert);
        }

        // 3. Compact 48px rail verification (triggered via fullscreen terminal auto-collapse)
        win.OpenFullScreenTerminal("qa-term-1");
        PumpUntil(win, () => !nav.IsPaneOpen && navContainers.ActualWidth <= 48.5, TimeSpan.FromSeconds(2));
        assert(!nav.IsPaneOpen, "Entering fullscreen terminal must collapse NavigationView to Compact 48px rail");

        foreach (var (itemName, gridName) in navItems)
        {
            var item = (NavigationViewItem)win.FindName(itemName)!;
            var grid = (Grid)win.FindName(gridName)!;

            assert(item.ActualWidth >= 32.0 && item.ActualWidth <= 48.5 && item.ActualHeight >= 32.0,
                $"Compact 48px '{itemName}' must fit compact rail cleanly without overflow (got {item.ActualWidth:F1}x{item.ActualHeight:F1})");
            assert(grid.Visibility == Visibility.Collapsed && grid.ActualWidth <= 0.5,
                $"Compact 48px '{itemName}' content grid must collapse with zero overflow (vis={grid.Visibility}, w={grid.ActualWidth:F1})");

            AssertItemHitTestable(win, item, $"Compact '{itemName}'", assert);
        }

        // 4. Clicking NavContainers from Compact 48px rail must navigate and restore Expanded 216px rail
        InvokeButtonBase(navContainers);
        PumpUntil(win, () => nav.IsPaneOpen && navContainers.ActualWidth >= 180.0, TimeSpan.FromSeconds(2));
        assert(nav.IsPaneOpen, "Clicking NavContainers from fullscreen terminal must restore Expanded 216px rail");
        assert(((UIElement)win.FindName("ContainersView")!).Visibility == Visibility.Visible,
            "Clicking NavContainers in Compact mode must switch to ContainersView");
        assert(((Grid)win.FindName("NavContainersContentGrid")!).Visibility == Visibility.Visible,
            "Restoring Expanded rail must make NavContainersContentGrid visible again");

        // Leave MainWindow back on FleetView
        InvokeButtonBase((ButtonBase)win.FindName("NavStatus")!);
        FlushDispatcher(win);
    }

    private static void AssertItemHitTestable(Window win, NavigationViewItem item, string label, Action<bool, string> assert)
    {
        Rect rect = GetBoundsInWindow(item, win);
        Point center = new(rect.Left + rect.Width / 2.0, rect.Top + rect.Height / 2.0);
        var hit = win.InputHitTest(center) as DependencyObject;
        assert(hit is not null && IsDescendantOf(hit, item),
            $"InputHitTest for {label} at {center} hit {DescribeVisualPath(hit)} instead of {item.Name}");
    }

    private static Rect GetBoundsInWindow(FrameworkElement element, Window win)
    {
        Point topLeft = element.TransformToAncestor(win).Transform(new Point(0, 0));
        return new Rect(topLeft, new Size(element.ActualWidth, element.ActualHeight));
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

    private static string DescribeVisualPath(DependencyObject? node)
    {
        if (node is null) return "null";
        var parts = new List<string>();
        DependencyObject? cur = node;
        for (int i = 0; i < 8 && cur is not null; i++)
        {
            string name = cur is FrameworkElement fe && !string.IsNullOrEmpty(fe.Name) ? $"#{fe.Name}" : "";
            parts.Add($"{cur.GetType().Name}{name}");
            cur = GetParent(cur);
        }
        return string.Join(" -> ", parts);
    }

    private static bool IsDescendantOf(DependencyObject node, DependencyObject ancestor)
    {
        DependencyObject? cur = node;
        while (cur is not null)
        {
            if (ReferenceEquals(cur, ancestor)) return true;
            cur = GetParent(cur);
        }
        return false;
    }

    private static void InvokeButtonBase(ButtonBase button)
    {
        if (UIElementAutomationPeer.CreatePeerForElement(button) is IInvokeProvider provider)
            provider.Invoke();
        else
            button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, button));
    }

    private static void PumpUntil(Window win, Func<bool> condition, TimeSpan timeout)
    {
        var sw = Stopwatch.StartNew();
        while (!condition() && sw.Elapsed < timeout)
        {
            FlushDispatcher(win);
            if (!condition())
                Thread.Sleep(15);
        }
        FlushDispatcher(win);
    }

    private static void FlushDispatcher(Window win)
    {
        win.UpdateLayout();
        win.Dispatcher.Invoke(() => { }, DispatcherPriority.Background);
        win.UpdateLayout();
    }
}
