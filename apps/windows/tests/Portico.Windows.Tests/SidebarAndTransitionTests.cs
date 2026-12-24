using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Portico.Windows.Controls;
using Portico.Windows.Models;
using Portico.Windows.Views;
using Wpf.Ui.Animations;
using Wpf.Ui.Controls;

namespace Portico.Windows.Tests;

internal static class SidebarAndTransitionTests
{
    public static void RunOnSta(Action<bool, string> assert)
    {
        bool prevSuppress = ViewTransitionHelper.SuppressAnimations;
        try
        {
            ViewTransitionHelper.SuppressAnimations = true;
            VerifySidebarContextAndFluent2Tokens(assert);
            VerifyViewTransitionHelper(assert);
        }
        finally
        {
            ViewTransitionHelper.SuppressAnimations = prevSuppress;
        }
    }

    private static void VerifySidebarContextAndFluent2Tokens(Action<bool, string> assert)
    {
        var sidebar = new SidebarView();
        var hosts = new List<HostItem>
        {
            new() { Id = "h-1", Name = "prod-api", Username = "ops" },
            new() { Id = "h-2", Name = "stg-web", Username = "ops" },
            new() { Id = "h-3", Name = "fp-box", Username = "ops" }
        };
        var snaps = new Dictionary<string, HostSnapshot>
        {
            ["h-1"] = new()
            {
                HostId = "h-1", HostName = "prod-api", Reachable = true,
                ActiveEndpoint = new EndpointHit { Label = "LAN", Address = "10.0.0.10", Port = 22, RttMs = 12 }
            },
            ["h-2"] = new()
            {
                HostId = "h-2", HostName = "stg-web", Reachable = false,
                AuthGuidance = new AuthFailureGuidance { Summary = "need auth" }
            },
            ["h-3"] = new()
            {
                HostId = "h-3", HostName = "fp-box", Reachable = false,
                Error = "host fingerprint mismatch for 'fp-box': expected SHA256:AAA, got SHA256:BBB"
            }
        };
        var sessions = new List<SidebarTerminalEntry>
        {
            new("term-1", "prod-api · LAN", "h-1")
        };

        // 1. Overview state: device switcher hidden to avoid fleet duplication; active sessions remain visible
        sidebar.UpdateData(hosts, snaps, inspectingHostId: null, showQuickDevices: false, sessions, activeFullScreenTermId: null);
        var termsSection = (UIElement)sidebar.FindName("TerminalsSection")!;
        var devSection = (UIElement)sidebar.FindName("DevicesSection")!;
        var btnBack = (ButtonBase)sidebar.FindName("BtnBackOverview")!;
        var devPanel = (Panel)sidebar.FindName("DevicesPanel")!;
        var termPanel = (Panel)sidebar.FindName("TerminalsPanel")!;

        assert(termsSection.Visibility == Visibility.Visible && termPanel.Children.Count == 1,
            "Active sessions section must remain visible on overview");
        assert(devSection.Visibility == Visibility.Collapsed && !sidebar.IsContextDeviceSwitcherVisible,
            "Device switcher must stay hidden on overview");

        // 2. Context transition: SetContextDeviceSwitcherVisible(true) reveals device switcher + back-to-overview button
        sidebar.SetContextDeviceSwitcherVisible(true);
        assert(sidebar.IsContextDeviceSwitcherVisible && devSection.Visibility == Visibility.Visible,
            "SetContextDeviceSwitcherVisible(true) must reveal DevicesSection");
        assert(btnBack.Visibility == Visibility.Visible,
            "Return-to-overview button must be visible whenever device switcher is active");
        assert(devPanel.Children.Count == 3,
            $"Expected 3 quick device rows, got {devPanel.Children.Count}");

        bool backFired = false;
        sidebar.BackToOverviewRequested += () => backFired = true;
        btnBack.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, btnBack));
        assert(backFired, "Clicking BtnBackOverview must raise BackToOverviewRequested");

        // 3. Verify 5-level Type Ramp (12px Caption), Cascadia Mono + Tabular RTT, and 6-7px semantic dots
        var headerText = (System.Windows.Controls.TextBlock)sidebar.FindName("TxtDevicesHeader")!;
        assert(Math.Abs(headerText.FontSize - 12.0) < 0.01, $"Header FontSize must be 12, got {headerText.FontSize}");

        var firstDeviceRow = (Border)devPanel.Children[0];
        var dots = CollectDescendants<Ellipse>(firstDeviceRow);
        assert(dots.Count == 1 && dots[0].Width is >= 6.0 and <= 7.0 && dots[0].Height is >= 6.0 and <= 7.0,
            "Device row must contain one 6-7px semantic status dot");

        var textBlocks = CollectDescendants<System.Windows.Controls.TextBlock>(firstDeviceRow);
        var rttBlock = textBlocks.FirstOrDefault(tb => tb.Text == "12ms");
        assert(rttBlock is not null, "Online device row must display RTT latency annotation (12ms)");
        assert(Math.Abs(rttBlock!.FontSize - 12.0) < 0.01, $"RTT FontSize must be 12, got {rttBlock.FontSize}");
        assert(!rttBlock.FontFamily.Source.Contains("Consolas", StringComparison.OrdinalIgnoreCase)
               && !rttBlock.FontFamily.Source.Contains("Cascadia Mono", StringComparison.OrdinalIgnoreCase),
            $"RTT must use Tabular UI Sans instead of Mono, got '{rttBlock.FontFamily.Source}'");
        assert(Typography.GetNumeralAlignment(rttBlock) == FontNumeralAlignment.Tabular,
            "RTT annotation must bind Tabular numeral alignment");

        // 4. Hide context switcher again
        sidebar.SetContextDeviceSwitcherVisible(false);
        assert(!sidebar.IsContextDeviceSwitcherVisible && devSection.Visibility == Visibility.Collapsed,
            "SetContextDeviceSwitcherVisible(false) must collapse DevicesSection");
        assert(termsSection.Visibility == Visibility.Visible,
            "Active sessions section must remain visible after hiding device switcher");
    }

    private static void VerifyViewTransitionHelper(Action<bool, string> assert)
    {
        var box = new Border
        {
            Opacity = 0.2,
            RenderTransform = new TranslateTransform(10, 12)
        };

        ViewTransitionHelper.SuppressAnimations = true;
        ViewTransitionHelper.AnimatePageEnter(box, offsetY: 8, durationMs: 175);
        assert(Math.Abs(box.Opacity - 1.0) < 0.001, "SuppressAnimations must restore Opacity=1");
        var tt = (TranslateTransform)box.RenderTransform;
        assert(Math.Abs(tt.X) < 0.001 && Math.Abs(tt.Y) < 0.001, "SuppressAnimations must reset TranslateTransform to (0,0)");

        // Native NavigationViewContentPresenter transition detection prevents double flicker.
        // NavigationViewContentPresenter inherits from WPF Frame, whose navigation attaches Content
        // into the visual tree once hosted in a Window and the Dispatcher pumps the navigation queue.
        var presenter = new NavigationViewContentPresenter { Transition = Transition.FadeInWithSlide };
        var childPage = new Grid();
        var hostWin = new Window
        {
            Width = 400,
            Height = 300,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -32000,
            Top = -32000,
            ShowInTaskbar = false,
            ShowActivated = false,
            Content = presenter
        };
        hostWin.Show();
        try
        {
            presenter.Content = childPage;
            hostWin.UpdateLayout();
            hostWin.Dispatcher.Invoke(() => { }, DispatcherPriority.Background);
            hostWin.UpdateLayout();
            assert(ViewTransitionHelper.IsNativeNavigationTransitionActive(childPage),
                "Must detect active NavigationViewContentPresenter native transition");

            presenter.Transition = Transition.None;
            assert(!ViewTransitionHelper.IsNativeNavigationTransitionActive(childPage),
                "Transition.None should not be flagged as active native transition");
        }
        finally
        {
            hostWin.Close();
        }
    }

    private static List<T> CollectDescendants<T>(DependencyObject root) where T : DependencyObject
    {
        var result = new List<T>();
        var queue = new Queue<DependencyObject>();
        queue.Enqueue(root);
        while (queue.Count > 0)
        {
            var cur = queue.Dequeue();
            if (cur is T match)
                result.Add(match);

            if (cur is FrameworkElement fe)
            {
                foreach (object child in LogicalTreeHelper.GetChildren(fe))
                {
                    if (child is DependencyObject dep)
                        queue.Enqueue(dep);
                }
            }
        }
        return result;
    }
}
