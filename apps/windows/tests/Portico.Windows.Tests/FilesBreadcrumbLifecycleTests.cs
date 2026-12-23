using System.Windows;
using System.Windows.Threading;
using Portico.Windows.Models;
using Portico.Windows.Views;
using Wpf.Ui.Controls;
using TextBox = System.Windows.Controls.TextBox;

namespace Portico.Windows.Tests;

/// <summary>
/// Regression tests for WPF-UI 4.3.0 BreadcrumbBar lifecycle inside FilesView:
/// ensures PathBreadcrumbBar.ItemsSource is never populated before Loaded+Visible
/// (preventing BreadcrumbBar.OnLoaded -> UpdateLastContainer NullReferenceException
/// when FilesView starts Collapsed in a real WPF Window with HwndSource).
/// </summary>
internal static class FilesBreadcrumbLifecycleTests
{
    public static void RunOnSta(Action<bool, string> assert)
    {
        var filesView = new FilesView
        {
            Width = 1080,
            Height = 700,
            Visibility = Visibility.Collapsed
        };

        var host1 = new HostItem
        {
            Id = "h-lifecycle-1",
            Name = "prod-api",
            Username = "ops",
            Profile = new HostProfile { WorkDir = "/srv/portico-prod" }
        };
        var host2 = new HostItem
        {
            Id = "h-lifecycle-2",
            Name = "gpu-lab",
            Username = "jimmy",
            Profile = new HostProfile { WorkDir = "/opt/models/llama" }
        };
        var entries = new List<RemoteFileEntry>
        {
            new() { Name = "crates", Path = "/srv/portico-prod/crates", IsDir = true, Permissions = "drwxr-xr-x" },
            new() { Name = "docker-compose.yml", Path = "/srv/portico-prod/docker-compose.yml", IsDir = false, Size = 2048, Permissions = "-rw-r--r--" }
        };

        var breadcrumbBar = filesView.FindName("PathBreadcrumbBar") as BreadcrumbBar;
        var breadcrumbBorder = filesView.FindName("BreadcrumbBorder") as UIElement;
        var pathEditorPanel = filesView.FindName("PathEditorPanel") as UIElement;
        var pathBox = filesView.FindName("PathBox") as TextBox;
        assert(breadcrumbBar is not null && breadcrumbBorder is not null && pathEditorPanel is not null && pathBox is not null,
            "FilesView must contain PathBreadcrumbBar, BreadcrumbBorder, PathEditorPanel, and PathBox");

        // (1) Call SetHost + LoadFixture while FilesView is Collapsed and NOT yet Loaded (before Window.Show)
        filesView.SetHost(host1, [host1, host2]);
        assert(breadcrumbBar!.ItemsSource is null,
            "SetHost before Loaded/Visible must keep PathBreadcrumbBar.ItemsSource == null");

        filesView.LoadFixture(host1, "/srv/portico-prod/crates", entries);
        assert(breadcrumbBar.ItemsSource is null,
            "LoadFixture before Loaded/Visible must keep PathBreadcrumbBar.ItemsSource == null");

        var win = new Window
        {
            Width = 1080,
            Height = 700,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -32000,
            Top = -32000,
            ShowInTaskbar = false,
            ShowActivated = false,
            Content = filesView
        };

        // Real off-screen Window.Show triggers HwndSource + BroadcastLoadedEvent across Collapsed subtrees
        win.Show();
        try
        {
            FlushDispatcher(win);
            assert(breadcrumbBar.IsLoaded, "PathBreadcrumbBar must report IsLoaded == true after Window.Show");
            assert(!breadcrumbBar.IsVisible, "PathBreadcrumbBar must report IsVisible == false while FilesView is Collapsed");
            assert(breadcrumbBar.ItemsSource is null,
                "PathBreadcrumbBar.ItemsSource must remain null after Loaded while FilesView is Collapsed");

            // (2) Transition FilesView to Visible -> BreadcrumbBar syncs all path segments and marks last segment IsLast == true
            filesView.Visibility = Visibility.Visible;
            FlushDispatcher(win);

            var visibleSegments = breadcrumbBar.ItemsSource?.Cast<BreadcrumbSegment>().ToList() ?? [];
            assert(visibleSegments.Count == 4,
                $"Expected 4 breadcrumb segments ('/', 'srv', 'portico-prod', 'crates') after becoming Visible, got {visibleSegments.Count}");
            assert(visibleSegments[0].Label == "/" && visibleSegments[0].TargetPath == "/" && !visibleSegments[0].IsLast,
                "First breadcrumb segment must be root '/' with IsLast == false");
            assert(visibleSegments[1].Label == "srv" && visibleSegments[1].TargetPath == "/srv" && !visibleSegments[1].IsLast,
                "Second breadcrumb segment must be 'srv' with TargetPath '/srv'");
            assert(visibleSegments[2].Label == "portico-prod" && visibleSegments[2].TargetPath == "/srv/portico-prod" && !visibleSegments[2].IsLast,
                "Third breadcrumb segment must be 'portico-prod'");
            assert(visibleSegments[3].Label == "crates" && visibleSegments[3].TargetPath == "/srv/portico-prod/crates" && visibleSegments[3].IsLast,
                "Final breadcrumb segment must be 'crates' with IsLast == true");

            // (3a) BeginPathEdit() / EndPathEdit() toggle must hide/restore BreadcrumbBar with zero exception
            filesView.BeginPathEdit();
            FlushDispatcher(win);
            assert(breadcrumbBorder!.Visibility == Visibility.Collapsed
                   && pathEditorPanel!.Visibility == Visibility.Visible
                   && pathBox!.Text == "/srv/portico-prod/crates",
                "BeginPathEdit must collapse BreadcrumbBorder and reveal PathEditorPanel with current path");
            assert(breadcrumbBar.ItemsSource is null,
                "PathBreadcrumbBar.ItemsSource must clear to null while BreadcrumbBorder is Collapsed during path edit");

            filesView.EndPathEdit();
            FlushDispatcher(win);
            assert(breadcrumbBorder!.Visibility == Visibility.Visible && pathEditorPanel!.Visibility == Visibility.Collapsed,
                "EndPathEdit must restore BreadcrumbBorder and collapse PathEditorPanel");
            var restoredSegments = breadcrumbBar.ItemsSource?.Cast<BreadcrumbSegment>().ToList() ?? [];
            assert(restoredSegments.Count == 4 && restoredSegments[^1].IsLast && restoredSegments[^1].TargetPath == "/srv/portico-prod/crates",
                $"EndPathEdit must restore all 4 breadcrumb segments cleanly, got {restoredSegments.Count}");

            // (3b) Switch Host while Collapsed, then expand again -> zero exception & new host path segments rendered
            filesView.Visibility = Visibility.Collapsed;
            FlushDispatcher(win);
            assert(breadcrumbBar.ItemsSource is null,
                "Collapsing FilesView must clear PathBreadcrumbBar.ItemsSource to null");

            filesView.SetHost(host2, [host1, host2]);
            FlushDispatcher(win);
            assert(breadcrumbBar.ItemsSource is null,
                "Switching host via SetHost while Collapsed must keep PathBreadcrumbBar.ItemsSource == null");

            filesView.Visibility = Visibility.Visible;
            FlushDispatcher(win);
            var host2Segments = breadcrumbBar.ItemsSource?.Cast<BreadcrumbSegment>().ToList() ?? [];
            assert(host2Segments.Count == 4,
                $"Expected 4 breadcrumb segments ('/', 'opt', 'models', 'llama') after expanding host2, got {host2Segments.Count}");
            assert(host2Segments[0].Label == "/"
                   && host2Segments[1].Label == "opt"
                   && host2Segments[2].Label == "models"
                   && host2Segments[3].Label == "llama"
                   && host2Segments[3].TargetPath == "/opt/models/llama"
                   && host2Segments[3].IsLast
                   && host2Segments.Take(3).All(s => !s.IsLast),
                "Expanding after Collapsed host switch must render host2 WorkDir segments with final IsLast == true");
        }
        finally
        {
            win.Close();
        }
    }

    private static void FlushDispatcher(Window win)
    {
        win.UpdateLayout();
        win.Dispatcher.Invoke(() => { }, DispatcherPriority.Background);
        win.UpdateLayout();
    }
}
