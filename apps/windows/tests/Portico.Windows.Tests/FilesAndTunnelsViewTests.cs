using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Threading;
using Portico.Windows.Models;
using Portico.Windows.Views;
using Wpf.Ui.Controls;
using TextBlock = System.Windows.Controls.TextBlock;
using TextBox = System.Windows.Controls.TextBox;

namespace Portico.Windows.Tests;

internal static class FilesAndTunnelsViewTests
{
    private static readonly double[] AllowedTypeRampSizes = [12.0, 14.0, 16.0, 20.0];

    public static void RunOnSta(Action<bool, string> assert)
    {
        VerifyFilesView(assert);
        VerifyTunnelsView(assert);
    }

    private static void VerifyFilesView(Action<bool, string> assert)
    {
        var filesView = new FilesView { Width = 1080, Height = 700 };
        var host1 = new HostItem { Id = "h-5090", Name = "5090-gpu-lab", Username = "jimmy" };
        var host2 = new HostItem { Id = "h-jp", Name = "gomami-jp", Username = "root" };
        filesView.SetHost(host1, [host1, host2]);

        var entries = new List<RemoteFileEntry>
        {
            new() { Name = "crates", Path = "/srv/portico-prod/crates", IsDir = true, Permissions = "drwxr-xr-x", ModifiedAt = "2026-12-21T18:12:00Z" },
            new() { Name = ".env", Path = "/srv/portico-prod/.env", IsDir = false, Size = 512, Permissions = "-rw-------", ModifiedAt = "2026-12-21T17:00:00Z" },
            new() { Name = "docker-compose.yml", Path = "/srv/portico-prod/docker-compose.yml", IsDir = false, Size = 4812, Permissions = "-rw-r--r--", ModifiedAt = "2026-12-21T17:40:00Z", Owner = "jimmy", Group = "docker" },
            new() { Name = "porticod-release.tar.gz", Path = "/srv/portico-prod/porticod-release.tar.gz", IsDir = false, Size = 8_912_896, Permissions = "-rw-r--r--", ModifiedAt = "2026-12-21T19:05:00Z" }
        };
        var jobs = new List<TransferJob>
        {
            new()
            {
                Id = "tr-1", FileName = "porticod-release.tar.gz", SourceLabel = "5090-gpu-lab", TargetLabel = "gomami-jp",
                Status = "running", CompletedBytes = 6_417_285, TotalBytes = 8_912_896, SpeedBytesPerSec = 28_416_409
            },
            new()
            {
                Id = "tr-2", FileName = "weights.safetensors", SourceLabel = "5090-gpu-lab", TargetLabel = "gomami-jp",
                Status = "paused", CompletedBytes = 500_000, TotalBytes = 2_000_000
            }
        };

        filesView.LoadFixture(host1, "/srv/portico-prod", entries, jobs);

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

        win.Show();
        FlushDispatcher(win);

        try
        {
            // 1. Native ui:BreadcrumbBar populated with segments after real off-screen Window load & edit-mode toggle works cleanly
            var breadcrumbBar = filesView.FindName("PathBreadcrumbBar") as BreadcrumbBar;
            assert(breadcrumbBar is not null, "FilesView must use native ui:BreadcrumbBar for path navigation");
            var segments = breadcrumbBar!.ItemsSource?.Cast<BreadcrumbSegment>().ToList() ?? [];
            assert(segments.Count == 3, $"Expected 3 breadcrumb segments ('/', 'srv', 'portico-prod'), got {segments.Count}");
            assert(segments[^1].IsLast && segments[^1].Label == "portico-prod",
                "Last breadcrumb segment must be marked IsLast == true");

            var breadcrumbBorder = (UIElement)filesView.FindName("BreadcrumbBorder")!;
            var pathEditorPanel = (UIElement)filesView.FindName("PathEditorPanel")!;
            var pathBox = (TextBox)filesView.FindName("PathBox")!;
            assert(breadcrumbBorder.Visibility == Visibility.Visible && pathEditorPanel.Visibility == Visibility.Collapsed,
                "FilesView must default to BreadcrumbBar display mode");

            filesView.BeginPathEdit();
            FlushDispatcher(win);
            assert(breadcrumbBorder.Visibility == Visibility.Collapsed
                   && pathEditorPanel.Visibility == Visibility.Visible
                   && pathBox.Text == "/srv/portico-prod",
                "BeginPathEdit must reveal PathEditorPanel pre-filled with current path");
            filesView.EndPathEdit();
            FlushDispatcher(win);
            assert(breadcrumbBorder.Visibility == Visibility.Visible && pathEditorPanel.Visibility == Visibility.Collapsed,
                "EndPathEdit must restore BreadcrumbBar display mode");
            var restoredSegments = breadcrumbBar.ItemsSource?.Cast<BreadcrumbSegment>().ToList() ?? [];
            assert(restoredSegments.Count == 3 && restoredSegments[^1].IsLast,
                $"EndPathEdit must restore 3 breadcrumb segments, got {restoredSegments.Count}");

            // 2. Directory filter + recursive search toggle + hidden dotfile filter
            var listPanel = (Panel)filesView.FindName("ListEntriesPanel")!;
            var initialRows = listPanel.Children.OfType<Border>().Where(b => AutomationProperties.GetAutomationId(b).StartsWith("FileRow_")).ToList();
            assert(initialRows.Count == 3, $"Hidden '.env' should be excluded by default; expected 3 rows, got {initialRows.Count}");

            var searchBox = (Wpf.Ui.Controls.TextBox)filesView.FindName("SearchBox")!;
            searchBox.Text = "compose";
            var filteredRows = listPanel.Children.OfType<Border>().Where(b => AutomationProperties.GetAutomationId(b).StartsWith("FileRow_")).ToList();
            assert(filteredRows.Count == 1, $"Filtering 'compose' must narrow to 1 row, got {filteredRows.Count}");
            searchBox.Text = "";

            var btnRecursive = (Wpf.Ui.Controls.Button)filesView.FindName("BtnRecursiveToggle")!;
            btnRecursive.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, btnRecursive));
            assert(btnRecursive.Content?.ToString() == "递归: 开", "Clicking recursive toggle must switch label to '递归: 开'");
            btnRecursive.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, btnRecursive));
            assert(btnRecursive.Content?.ToString() == "递归: 关", "Clicking recursive toggle again must restore '递归: 关'");

            // 3. Right Single-File Property Inspector has Open/Edit, Download, Copy Path, Cross-Host Transfer
            var inspectorPane = (UIElement)filesView.FindName("InspectorPane")!;
            var inspectorContent = (Panel)filesView.FindName("InspectorContent")!;
            assert(inspectorPane.Visibility == Visibility.Visible, "FilesView LoadFixture must open right property inspector");
            assert(FindByAutomationId<Wpf.Ui.Controls.Button>(inspectorContent, "BtnInspectorOpenEdit") is not null
                   && FindByAutomationId<Wpf.Ui.Controls.Button>(inspectorContent, "BtnInspectorDownload") is not null
                   && FindByAutomationId<Wpf.Ui.Controls.Button>(inspectorContent, "BtnInspectorCopyPath") is not null
                   && FindByAutomationId<Wpf.Ui.Controls.Button>(inspectorContent, "BtnInspectorCrossTransfer") is { IsEnabled: true },
                "Right inspector must expose Open/Edit, Download, Copy Path, and enabled Cross-Host Direct Transfer");

            // 4. Bottom Cross-Host Resumable Transfer Drawer renders running (Pause/Cancel) + paused (Resume/Cancel) + slim bars
            var transferDrawer = (UIElement)filesView.FindName("TransferDrawer")!;
            var transfersPanel = (Panel)filesView.FindName("TransfersPanel")!;
            assert(transferDrawer.Visibility == Visibility.Visible, "TransferDrawer must be visible with active transfer jobs");
            assert(FindByAutomationId<Wpf.Ui.Controls.Button>(transfersPanel, "BtnTransferPause_tr-1") is not null
                   && FindByAutomationId<Wpf.Ui.Controls.Button>(transfersPanel, "BtnTransferResume_tr-2") is not null
                   && FindByAutomationId<Wpf.Ui.Controls.Button>(transfersPanel, "BtnTransferCancel_tr-1") is not null
                   && filesView.FindName("BtnClearTransfers") is Wpf.Ui.Controls.Button,
                "TransferDrawer must expose Pause, Resume, Cancel, and Clear Finished controls");
            var transferBars = CollectDescendants<ProgressBar>(transfersPanel);
            assert(transferBars.Count == 2 && transferBars.All(b => b.Height is >= 3.0 and <= 4.0),
                "TransferDrawer progress bars must use 3-4px slim Fluent ModernProgressBar");

            // 5. Strict 5-level Type Ramp in FilesView
            VerifyTypeRamp(filesView, "FilesView (list + inspector + transfers)", assert);
        }
        finally
        {
            win.Close();
        }
    }

    private static void VerifyTunnelsView(Action<bool, string> assert)
    {
        var tunnelsView = new TunnelsView { Width = 1080, Height = 720 };
        var host = new HostItem { Id = "h-5090", Name = "5090-gpu-lab", Username = "jimmy" };
        tunnelsView.SetHost(host);

        var rules = new List<PortForwardRuleStatusModel>
        {
            new()
            {
                Rule = new PortForwardRuleModel
                {
                    Id = "rule-1", HostId = "h-5090", HostName = "5090-gpu-lab", Kind = "local",
                    Label = "vLLM API", BindAddress = "127.0.0.1", LocalPort = 8000, RemoteHost = "127.0.0.1", RemotePort = 8000, AutoStart = true
                },
                Active = true, ActiveConnections = 4, AccessUrl = "http://127.0.0.1:8000"
            },
            new()
            {
                Rule = new PortForwardRuleModel
                {
                    Id = "rule-2", HostId = "h-5090", HostName = "5090-gpu-lab", Kind = "dynamic_socks5",
                    Label = "实验室 SOCKS5 代理", BindAddress = "127.0.0.1", LocalPort = 1080, AutoStart = false
                },
                Active = false, AccessUrl = "socks5h://127.0.0.1:1080"
            }
        };
        var ephemeral = new List<TunnelInfo>
        {
            new() { Id = "tun-1", HostName = "5090-gpu-lab", LocalPort = 6006, RemoteHost = "127.0.0.1", RemotePort = 6006, TtlSecs = 1800 }
        };
        var ports = new List<ListeningPort>
        {
            new() { Proto = "tcp", BindAddress = "0.0.0.0", Port = 22, Process = "sshd", Pid = 900 },
            new() { Proto = "tcp", BindAddress = "0.0.0.0", Port = 8000, Container = "vllm-inference", Pid = 4120 },
            new() { Proto = "tcp", BindAddress = "127.0.0.1", Port = 6006, Process = "tensorboard", Pid = 9812 }
        };

        tunnelsView.LoadFixture(rules, ephemeral, ports);

        // 1. Panel 1: Inline 3-Mode Builder Card (-L / -R / -D SOCKS5 + checkboxes)
        var modeSocks = (RadioButton)tunnelsView.FindName("ModeSocks5Radio")!;
        var modeLocal = (RadioButton)tunnelsView.FindName("ModeLocalRadio")!;
        var remoteHostField = (UIElement)tunnelsView.FindName("RemoteHostField")!;
        var socksPreview = (UIElement)tunnelsView.FindName("SocksPreviewBar")!;
        var localPortBox = (Wpf.Ui.Controls.TextBox)tunnelsView.FindName("LocalPortBox")!;
        var chkPersist = (CheckBox)tunnelsView.FindName("ChkSavePersistent")!;
        var chkAuto = (CheckBox)tunnelsView.FindName("ChkAutoStart")!;
        var btnCreate = (Wpf.Ui.Controls.Button)tunnelsView.FindName("BtnCreateTunnel")!;

        assert(remoteHostField.Visibility == Visibility.Visible && socksPreview.Visibility == Visibility.Collapsed,
            "Default -L mode must show remote fields and hide SOCKS5 preview");

        modeSocks.IsChecked = true;
        assert(remoteHostField.Visibility == Visibility.Collapsed
               && socksPreview.Visibility == Visibility.Visible
               && localPortBox.Text == "1080",
            "Switching to -D SOCKS5 must hide remote fields, reveal SOCKS5 preview, and default port to 1080");
        VerifyTypeRamp(tunnelsView, "TunnelsView (-D SOCKS5 mode)", assert);

        modeLocal.IsChecked = true;
        chkPersist.IsChecked = false;
        assert(chkAuto.Visibility == Visibility.Collapsed && btnCreate.Content?.ToString() == "立即开启",
            "Unchecking persistent rule must hide auto-start option and switch CTA to '立即开启'");
        chkPersist.IsChecked = true;

        // 2. Panel 2A: Independent CardControl Persistent Rules with native ToggleSwitch
        var savedPanel = (Panel)tunnelsView.FindName("SavedRulesPanel")!;
        var ruleCards = CollectDescendants<CardControl>(savedPanel);
        assert(ruleCards.Count == 2, $"Expected 2 independent CardControl persistent rules, got {ruleCards.Count}");
        var toggle1 = FindByAutomationId<ToggleSwitch>(savedPanel, "TunnelRuleToggle_rule-1");
        var toggle2 = FindByAutomationId<ToggleSwitch>(savedPanel, "TunnelRuleToggle_rule-2");
        assert(toggle1 is { IsChecked: true } && toggle2 is { IsChecked: false },
            "Persistent rule CardControls must pair native ToggleSwitch matching active state");

        // 3. Panel 2B: Ephemeral Loopback Tunnels with TTL & sole persistent '浏览器打开' button
        var tempPanel = (Panel)tunnelsView.FindName("TunnelsPanel")!;
        var tempCards = CollectDescendants<CardControl>(tempPanel);
        assert(tempCards.Count == 1, $"Expected 1 ephemeral tunnel CardControl, got {tempCards.Count}");
        var tempTexts = CollectDescendants<TextBlock>(tempPanel).Select(t => t.Text).ToList();
        assert(tempTexts.Any(t => t.Contains("TTL 1800s", StringComparison.Ordinal)),
            "Ephemeral tunnel row must display TTL metadata");
        var btnBrowser = FindByAutomationId<Wpf.Ui.Controls.Button>(tempPanel, "BtnOpenBrowser_tun-1");
        assert(btnBrowser is not null && btnBrowser.Content?.ToString() == "浏览器打开",
            "Ephemeral tunnel row must expose '浏览器打开' action button");
        var persistentTempBtns = CollectDescendants<Wpf.Ui.Controls.Button>(tempCards[0])
            .Where(b => !IsInsideHoverOverlay(b)).ToList();
        assert(persistentTempBtns.Count == 1,
            $"Ephemeral tunnel CardControl must have at most 1 persistent button, got {persistentTempBtns.Count}");

        // 4. Panel 3: Remote Listening Ports Auto-Sniffer with 1-click -L mapping (hiding sshd:22 by default)
        var portsPanel = (Panel)tunnelsView.FindName("PortsPanel")!;
        var portCards = CollectDescendants<CardControl>(portsPanel);
        assert(portCards.Count == 2, $"System port 22 should be filtered by default; expected 2 port CardControls, got {portCards.Count}");
        assert(FindByAutomationId<Wpf.Ui.Controls.Button>(portsPanel, "BtnMapPort_8000") is not null
               && FindByAutomationId<Wpf.Ui.Controls.Button>(portsPanel, "BtnMapPort_6006") is not null,
            "Remote port sniffer cards must provide 1-click -L mapping buttons");

        // 5. Strict 5-level Type Ramp + Mono/Tabular numerals
        var portSpec = CollectDescendants<TextBlock>(portsPanel).First(t => t.Text.Contains(":8000", StringComparison.Ordinal));
        assert(portSpec.FontFamily.Source.Contains("Cascadia Mono", StringComparison.OrdinalIgnoreCase)
               && Typography.GetNumeralAlignment(portSpec) == FontNumeralAlignment.Tabular,
            "Remote port numbers must use Cascadia Mono + Tabular numerals");

        VerifyTypeRamp(tunnelsView, "TunnelsView (-L mode with all 3 panels)", assert);
    }

    private static void VerifyTypeRamp(DependencyObject root, string context, Action<bool, string> assert)
    {
        foreach (var tb in CollectDescendants<TextBlock>(root))
        {
            bool allowed = AllowedTypeRampSizes.Any(sz => Math.Abs(tb.FontSize - sz) < 0.01);
            assert(allowed, $"{context}: TextBlock '{tb.Text}' has non-ramp FontSize={tb.FontSize} (allowed: 12/14/16/20)");
        }
    }

    private static bool IsInsideHoverOverlay(DependencyObject node)
    {
        for (var cur = LogicalTreeHelper.GetParent(node); cur is not null; cur = LogicalTreeHelper.GetParent(cur))
        {
            if (cur is Border b && Panel.GetZIndex(b) >= 2 && Math.Abs(b.Opacity) < 0.01)
                return true;
        }
        return false;
    }

    private static T? FindByAutomationId<T>(DependencyObject root, string automationId) where T : DependencyObject
        => CollectDescendants<T>(root).FirstOrDefault(el => AutomationProperties.GetAutomationId(el) == automationId);

    private static List<T> CollectDescendants<T>(DependencyObject root) where T : DependencyObject
    {
        var result = new List<T>();
        var visited = new HashSet<DependencyObject>();
        var queue = new Queue<DependencyObject>();
        if (visited.Add(root))
            queue.Enqueue(root);

        while (queue.Count > 0)
        {
            var cur = queue.Dequeue();
            if (cur is T match)
                result.Add(match);

            if (cur is CardControl cc && cc.Header is DependencyObject cardHeader && visited.Add(cardHeader))
                queue.Enqueue(cardHeader);
            if (cur is CardExpander ce && ce.Header is DependencyObject expHeader && visited.Add(expHeader))
                queue.Enqueue(expHeader);

            if (cur is FrameworkElement fe)
            {
                foreach (object child in LogicalTreeHelper.GetChildren(fe))
                {
                    if (child is DependencyObject dep && visited.Add(dep))
                        queue.Enqueue(dep);
                }
            }
        }
        return result;
    }

    private static void FlushDispatcher(Window win)
    {
        win.UpdateLayout();
        win.Dispatcher.Invoke(() => { }, DispatcherPriority.Background);
        win.UpdateLayout();
    }
}
