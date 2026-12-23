using System.Diagnostics;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Wpf;
using Portico.Windows.Themes;
using Portico.Windows.Views;
using Wpf.Ui.Controls;

namespace Portico.Windows.Tests;

internal static class MainWindowShellTests
{
    public static void VerifyShellAndAirspace(MainWindow win, Application app, Action<bool, string> assert)
    {
        assert(win.WindowBackdropType == WindowBackdropType.Tabbed,
            $"MainWindow must use Mica Alt (Tabbed), got {win.WindowBackdropType}");
        assert(win.Background is SolidColorBrush bg && bg.Color.A == 0,
            "MainWindow Background must be Transparent so Mica Alt shines through");
        assert(win.FindName("SearchBoxShell") is null,
            "Hand-crafted SearchBoxShell must be removed in favor of native AutoSuggestBox");

        var searchBox = win.FindName("TitleSearchBox") as AutoSuggestBox;
        assert(searchBox is not null, "TitleSearchBox must be a native WPF-UI AutoSuggestBox");
        assert(win.ResolveSearchTarget("10.0.0.10")?.Id == "h-1",
            "AutoSuggestBox search resolution must match hosts by IP address");
        assert(win.ResolveSearchTarget("web")?.Id == "h-2",
            "AutoSuggestBox search resolution must match hosts by tag");

        var dialogHost = win.FindName("RootContentDialogHost") as ContentDialogHost;
        assert(dialogHost is not null && win.DialogService.IsHostAttached,
            "RootContentDialogHost must be mounted and attached to MainWindow.DialogService");
        assert(win.FindName("WorkspaceCanvas") is Border,
            "WorkspaceCanvas must wrap the right-side LayerFillColorDefaultBrush workspace");

        var nav = win.FindName("RootNavigation") as NavigationView;
        assert(nav is not null && nav.Transition == Wpf.Ui.Animations.Transition.FadeInWithSlide,
            $"RootNavigation must enable Transition.FadeInWithSlide, got {nav?.Transition}");

        var sidebar = win.FindName("Sidebar") as SidebarView;
        assert(sidebar is not null && !sidebar.IsContextDeviceSwitcherVisible,
            "Sidebar context device switcher must be hidden on Hosts Overview");

        VerifyMultiSessionWebViewAirspace(win, assert);
        VerifyMicaBackdropSimulation(app, assert);
    }

    public static void VerifyDetailTunnelsCompactRailAndNarrowServicesToggle(
        MainWindow win,
        NavigationView nav,
        SidebarView sidebar,
        UIElement detailShell,
        UIElement rightPane,
        UIElement filesView,
        Action<bool, string> assert)
    {
        // Regression lock: at 920-1039px width with docked right terminal open, clicking BtnDetailServices
        // must collapse the right docked terminal and reveal the right Services split pane.
        var btnDetailServices = (ButtonBase)win.FindName("BtnDetailServices")!;
        var btnDetailTerminal = (ButtonBase)win.FindName("BtnDetailTerminal")!;
        var rightTermContainer = (UIElement)win.FindName("RightTerminalContainer")!;
        double prevWidth = win.Width;
        try
        {
            win.Width = 980;
            FlushDispatcher(win);
            InvokeButtonBase(btnDetailTerminal);
            FlushDispatcher(win);
            assert(rightTermContainer.Visibility == Visibility.Visible && rightPane.Visibility == Visibility.Collapsed,
                "At 980px width, opening docked terminal must show RightTerminalContainer and hide Services pane");

            InvokeButtonBase(btnDetailServices);
            FlushDispatcher(win);
            assert(rightTermContainer.Visibility == Visibility.Collapsed && rightPane.Visibility == Visibility.Visible,
                "At 980px width (920-1039px range), clicking BtnDetailServices must collapse right docked terminal and open Services pane");
        }
        finally
        {
            win.Width = prevWidth;
            FlushDispatcher(win);
        }

        // Verify underline Pivot tabs (Files & Tunnels) and dynamic Sidebar device switcher visibility
        assert(sidebar.IsContextDeviceSwitcherVisible,
            "Sidebar context device switcher must expand when entering Host Detail");

        var tabTunnels = win.FindName("DetailTabTunnels") as RadioButton;
        var tunnelsView = win.FindName("TunnelsView") as UIElement;
        assert(tabTunnels is not null && tunnelsView is not null, "DetailTabTunnels and TunnelsView must exist");
        tabTunnels!.IsChecked = true;
        FlushDispatcher(win);
        assert(tunnelsView!.Visibility == Visibility.Visible && filesView.Visibility == Visibility.Collapsed,
            "Checking DetailTabTunnels must switch to TunnelsView");
        assert(sidebar.IsContextDeviceSwitcherVisible,
            "Sidebar context device switcher must remain visible on Tunnels subview");

        // Fullscreen terminal cockpit must auto-collapse NavigationView to Compact rail and restore on exit
        assert(nav.IsPaneOpen, "NavigationView pane should be expanded before entering fullscreen terminal");
        win.OpenFullScreenTerminal("qa-term-1");
        FlushDispatcher(win);
        assert(!nav.IsPaneOpen, "Entering fullscreen terminal must auto-collapse IsPaneOpen to false (Compact rail)");
        assert(!sidebar.IsContextDeviceSwitcherVisible,
            "Sidebar context device switcher must hide in fullscreen terminal");

        // Returning to NavStatus must restore expanded pane and hide quick device switcher
        InvokeButtonBase((ButtonBase)win.FindName("NavStatus")!);
        FlushDispatcher(win);
        assert(nav.IsPaneOpen, "Leaving fullscreen terminal must automatically restore IsPaneOpen");
        assert(((UIElement)win.FindName("FleetView")!).Visibility == Visibility.Visible
            && detailShell.Visibility == Visibility.Collapsed,
            "Clicking NavStatus must return to FleetView");
        assert(!sidebar.IsContextDeviceSwitcherVisible,
            "Returning to Hosts Overview must hide Sidebar context device switcher");
    }

    private static void VerifyMultiSessionWebViewAirspace(MainWindow win, Action<bool, string> assert)
    {
        var webViewHost = win.TerminalViewForTesting.FindName("WebViewHost") as Panel;
        assert(webViewHost is not null, "TerminalView must contain WebViewHost panel");

        var activeWebView = new WebView2 { Visibility = Visibility.Visible };
        var inactiveWebView = new WebView2 { Visibility = Visibility.Collapsed };
        var switchedWebView = new WebView2 { Visibility = Visibility.Visible };
        webViewHost!.Children.Add(activeWebView);
        webViewHost.Children.Add(inactiveWebView);
        webViewHost.Children.Add(switchedWebView);
        try
        {
            var confirmTask = win.DialogService.ShowConfirmAsync("Airspace Test", "Verify multi-session WebView2 visibility");
            FlushDispatcher(win);
            assert(win.DialogService.IsOverlaySuspended,
                "DialogService must suspend overlay while ContentDialog is open");
            assert(activeWebView.Visibility == Visibility.Hidden,
                "Active Visible WebView2 must be hidden while ContentDialog is open");
            assert(inactiveWebView.Visibility == Visibility.Collapsed,
                "Inactive Collapsed WebView2 must remain Collapsed while ContentDialog is open");
            assert(switchedWebView.Visibility == Visibility.Hidden,
                "Second Visible WebView2 must be hidden while ContentDialog is open");

            // Simulate session switched to Collapsed while dialog is active.
            switchedWebView.Visibility = Visibility.Collapsed;

            assert(win.DialogService.TryDismissActiveDialog(ContentDialogResult.None),
                "TryDismissActiveDialog must dismiss the active ContentDialog");
            PumpUntil(win, () => confirmTask.IsCompleted && !win.DialogService.IsOverlaySuspended, TimeSpan.FromSeconds(3));

            assert(confirmTask.IsCompleted && !confirmTask.IsFaulted,
                $"Dismissed ContentDialog task should complete without fault (fault={confirmTask.Exception?.GetBaseException().Message})");
            assert(!win.DialogService.IsOverlaySuspended,
                "DialogService must resume overlay after ContentDialog closes");
            assert(activeWebView.Visibility == Visibility.Visible,
                "Originally Visible WebView2 must restore to Visible after ContentDialog closes");
            assert(inactiveWebView.Visibility == Visibility.Collapsed,
                "Originally Collapsed inactive WebView2 must stay Collapsed after ContentDialog closes");
            assert(switchedWebView.Visibility == Visibility.Collapsed,
                "WebView2 switched to Collapsed during suspension must NOT be forced back to Visible");
        }
        finally
        {
            webViewHost.Children.Remove(activeWebView);
            webViewHost.Children.Remove(inactiveWebView);
            webViewHost.Children.Remove(switchedWebView);
        }
    }

    private static void VerifyMicaBackdropSimulation(Application app, Action<bool, string> assert)
    {
        ThemeManager.Apply(AppThemeMode.Light, app);
        assert(Portico.Windows.QA.OffscreenRenderer.ResolveMicaBackdropBrush(app) is LinearGradientBrush,
            "OffscreenRenderer Light Mica Alt backdrop must resolve a LinearGradientBrush");
        ThemeManager.Apply(AppThemeMode.Dark, app);
        assert(Portico.Windows.QA.OffscreenRenderer.ResolveMicaBackdropBrush(app) is RadialGradientBrush,
            "OffscreenRenderer Dark Mica Alt backdrop must resolve a RadialGradientBrush");
        ThemeManager.Apply(AppThemeMode.Light, app);
    }

    private static void PumpUntil(Window win, Func<bool> condition, TimeSpan timeout)
    {
        var sw = Stopwatch.StartNew();
        while (!condition() && sw.Elapsed < timeout)
        {
            FlushDispatcher(win);
            if (!condition())
                Thread.Sleep(10);
        }
        FlushDispatcher(win);
    }

    private static void InvokeButtonBase(ButtonBase button)
    {
        if (UIElementAutomationPeer.CreatePeerForElement(button) is IInvokeProvider provider)
            provider.Invoke();
        else
            button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, button));
    }

    private static void FlushDispatcher(Window win)
    {
        win.UpdateLayout();
        win.Dispatcher.Invoke(() => { }, DispatcherPriority.Background);
        win.UpdateLayout();
    }
}
