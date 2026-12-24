using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using Portico.Windows.Models;
using Portico.Windows.Views;
using Wpf.Ui.Controls;
using TextBlock = System.Windows.Controls.TextBlock;

namespace Portico.Windows.Tests;

internal static class HostDetailViewTests
{
    private static readonly double[] AllowedTypeRampSizes = [12.0, 14.0, 16.0, 20.0];

    public static void RunOnSta(Action<bool, string> assert)
    {
        var detail = new HostDetailView { Width = 1120, Height = 760 };
        var (host, snap, services, rules) = BuildSampleData();

        (HostItem Host, string? Dir)? launchedWorkspace = null;
        (string HostId, string Cmd)? terminalCmd = null;
        bool probeTriggered = false;

        detail.LaunchWorkspaceTerminalRequested += (h, dir) => launchedWorkspace = (h, dir);
        detail.OpenTerminalCommandRequested += (hid, cmd) => terminalCmd = (hid, cmd);
        detail.ProbeEndpointsRequested += _ => probeTriggered = true;

        detail.SetPolicyRules(rules);
        detail.UpdateHost(host, snap, [host]);
        detail.LoadQaServicesReport(host, services);

        // 1. Legacy MetricRingControl permanently removed from assembly
        assert(typeof(HostDetailView).Assembly.GetType("Portico.Windows.Controls.MetricRingControl") is null,
            "MetricRingControl must remain permanently deleted from Portico.Windows");

        // 2. Strict 5-level Fluent 2 Type Ramp across HostDetailView, ServicesSection & SecurityPolicySection
        VerifyTypeRamp(detail, "HostDetailView (online GPU host)", assert);

        // 3. Server Config CardExpander: collapsed by default, contains kernel, endpoints, and auth hosting details
        var specsExpander = detail.FindName("SpecsExpander") as CardExpander;
        assert(specsExpander is not null && !specsExpander.IsExpanded,
            "Server Config must use official ui:CardExpander collapsed by default");
        var specsPanel = (Panel)detail.FindName("SpecsRowsPanel")!;
        var specTexts = CollectDescendants<TextBlock>(specsPanel).Select(t => t.Text).ToList();
        assert(specTexts.Any(t => t.Contains("6.11.0", StringComparison.Ordinal)),
            "Specs CardExpander must include kernel version");
        assert(specTexts.Any(t => t.Contains("192.168.8.142:22", StringComparison.Ordinal)),
            "Specs CardExpander must include multi-endpoint summary");
        assert(specTexts.Any(t => t.Contains("密钥库 Vault 托管", StringComparison.Ordinal)),
            "Specs CardExpander must include auth hosting mode");

        // 4. 3 Fluent single-track 4px ProgressBar resource cards (CPU/GPU with temp, RAM/VRAM, Total Storage)
        var computeBars = CollectDescendants<ProgressBar>((DependencyObject)detail.FindName("ComputeBarsPanel")!);
        var memoryBars = CollectDescendants<ProgressBar>((DependencyObject)detail.FindName("MemoryBarsPanel")!);
        var storageBars = CollectDescendants<ProgressBar>((DependencyObject)detail.FindName("StorageBarsPanel")!);
        assert(computeBars.Count == 1 && memoryBars.Count == 1 && storageBars.Count == 1,
            $"Expected 1 single-track bar per metric slot (compute/memory/storage); got {computeBars.Count}/{memoryBars.Count}/{storageBars.Count}");
        assert(computeBars.Concat(memoryBars).Concat(storageBars).All(b => b.Height is >= 3.0 and <= 4.0),
            "All telemetry card ProgressBars must be 3-4px slim Fluent bars");

        var txtComputeDetail = (TextBlock)detail.FindName("TxtComputeDetail")!;
        assert(txtComputeDetail.Text.Contains("54°C", StringComparison.Ordinal)
               && !txtComputeDetail.FontFamily.Source.Contains("Consolas", StringComparison.OrdinalIgnoreCase)
               && Typography.GetNumeralAlignment(txtComputeDetail) == FontNumeralAlignment.Tabular,
            "CPU/GPU card detail must show GPU temperature with Tabular UI Sans numerals");

        // 5. Multi-mount disk storage independent ProgressBars
        var disksPanel = (Panel)detail.FindName("DisksPanel")!;
        var diskBars = CollectDescendants<ProgressBar>(disksPanel);
        assert(diskBars.Count == 2, $"Expected 2 independent mount-point ProgressBars, got {diskBars.Count}");

        // 6. Device Profile: 1-click workspace terminal launch + official ui:InfoBar AI safety caution
        var workspacesPanel = (Panel)detail.FindName("WorkspacesPanel")!;
        var cautionBar = FindByAutomationId<InfoBar>(workspacesPanel, "HostCautionInfoBar_0");
        assert(cautionBar is { IsOpen: true, Severity: InfoBarSeverity.Warning },
            "AI safety caution must render as an open Warning ui:InfoBar");

        var btnWsTerm = FindByAutomationId<Wpf.Ui.Controls.Button>(workspacesPanel, "BtnLaunchWorkspace_vllm-infer");
        assert(btnWsTerm is not null, "Workspace row must provide 1-click terminal launch button");
        btnWsTerm!.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, btnWsTerm));
        assert(launchedWorkspace is { Dir: "/srv/vllm" },
            "Clicking workspace terminal button must invoke LaunchWorkspaceTerminalRequested with workspace root");

        // 7. Right Pane: Services (CardControl stack + InfoBar alert), Docker Containers (CardControl stack), and Switch to Split Terminal
        var btnSwitchTerm = detail.FindName("BtnSwitchRightTerminal") as Wpf.Ui.Controls.Button;
        assert(btnSwitchTerm is not null, "RightInspectorPane header must offer quick switch to split ConPTY terminal");
        launchedWorkspace = null;
        btnSwitchTerm!.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, btnSwitchTerm));
        assert(launchedWorkspace is { Host.Id: "h-5090", Dir: null },
            "Clicking BtnSwitchRightTerminal must invoke LaunchWorkspaceTerminalRequested with null dir to switch right pane to ConPTY terminal");

        var svcSection = (HostServicesSectionControl)detail.FindName("ServicesSection")!;
        var svcAlertInfoBar = svcSection.FindName("AlertInfoBar") as InfoBar;
        assert(svcAlertInfoBar is { IsOpen: true, Severity: InfoBarSeverity.Error },
            "HostServicesSectionControl must show Error ui:InfoBar when failed services exist");

        // Switch to All services to inspect both running and failed CardControl rows
        ((RadioButton)svcSection.FindName("TabAll")!).IsChecked = true;
        var svcListPanel = (Panel)svcSection.FindName("ServicesListPanel")!;
        var svcCards = CollectDescendants<CardControl>(svcListPanel);
        assert(svcCards.Count == 2, $"Expected 2 independent CardControl service rows, got {svcCards.Count}");
        assert(svcCards.All(c => c.MinHeight is >= 56.0 and <= 64.0),
            "Service CardControl rows must enforce 56-64px height");
        assert(svcListPanel.Children.OfType<FrameworkElement>().All(el => Math.Abs(el.Margin.Bottom - 4.0) < 0.01),
            "Service row stack must maintain 4px vertical gap");
        foreach (var card in svcCards)
        {
            var persistentBtns = CollectDescendants<Wpf.Ui.Controls.Button>(card)
                .Where(b => !IsInsideHoverOverlay(b))
                .ToList();
            assert(persistentBtns.Count <= 1,
                $"Service row CardControl must have at most 1 persistent action button, got {persistentBtns.Count}");
        }

        // Right Docker Containers panel uses independent CardControl rows
        var rightContainersPanel = (Panel)detail.FindName("RightContainersPanel")!;
        var containerCards = CollectDescendants<CardControl>(rightContainersPanel);
        assert(containerCards.Count == 2, $"Expected 2 Docker container CardControl rows, got {containerCards.Count}");

        // 8. HostSecurityPolicyControl: expanded tabs, path whitelist/blacklist, rule CardControls, and strict Type Ramp
        var secPolicy = (HostSecurityPolicyControl)detail.FindName("SecurityPolicySection")!;
        var btnAdv = (Wpf.Ui.Controls.Button)secPolicy.FindName("BtnToggleAdvanced")!;
        btnAdv.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, btnAdv));
        var rulesPanel = (Panel)secPolicy.FindName("RulesListPanel")!;
        assert(CollectDescendants<CardControl>(rulesPanel).Count == 1,
            "HostSecurityPolicyControl must render matched policy rules as independent CardControl rows");
        assert(((Wpf.Ui.Controls.TextBox)secPolicy.FindName("TxtAllowedPaths")!).Text.Contains("/srv/vllm", StringComparison.Ordinal)
               && ((Wpf.Ui.Controls.TextBox)secPolicy.FindName("TxtDenyPaths")!).Text.Contains("/srv/vllm/.env", StringComparison.Ordinal),
            "HostSecurityPolicyControl must preserve AllowedWritePaths and DenyPaths bindings");
        VerifyTypeRamp(secPolicy, "HostSecurityPolicyControl (expanded)", assert);

        // 9. Fingerprint Conflict & Auth Guidance render native open ui:InfoBar
        var fpSnap = new HostSnapshot
        {
            HostId = host.Id, HostName = host.Name, Reachable = false,
            Error = "host fingerprint mismatch for '5090-gpu-lab': expected SHA256:AAAA1111, got SHA256:BBBB2222"
        };
        detail.UpdateHost(host, fpSnap, [host]);
        var fpBar = (InfoBar)detail.FindName("FingerprintInfoBar")!;
        assert(fpBar.IsOpen && fpBar.Visibility == Visibility.Visible && fpBar.Severity == InfoBarSeverity.Warning,
            "Fingerprint conflict must render native open Warning ui:InfoBar");
        VerifyTypeRamp(detail, "HostDetailView (fingerprint conflict)", assert);

        var authSnap = new HostSnapshot
        {
            HostId = host.Id, HostName = host.Name, Reachable = false,
            AuthGuidance = new AuthFailureGuidance { Summary = "需要密码或 1Password 验证", OnePasswordAgentAvailable = true }
        };
        detail.UpdateHost(host, authSnap, [host]);
        var authBar = (InfoBar)detail.FindName("AuthGuidanceInfoBar")!;
        assert(authBar.IsOpen && authBar.Visibility == Visibility.Visible && authBar.Severity == InfoBarSeverity.Warning,
            "Auth guidance must render native open Warning ui:InfoBar");
        VerifyTypeRamp(detail, "HostDetailView (auth guidance)", assert);

        assert(!probeTriggered && terminalCmd is null, "No unintended probe/terminal callbacks during render");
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

    private static (HostItem, HostSnapshot, HostServicesReport, List<PolicyRuleItem>) BuildSampleData()
    {
        var host = new HostItem
        {
            Id = "h-5090", Name = "5090-gpu-lab", Group = "Workstations", Username = "jimmy", Tier = "prod",
            Auth = new HostAuthRef { Type = "vault_secret", SecretId = "sec-1" },
            Fingerprint = "SHA256:9xK2abc1234567890",
            Endpoints =
            [
                new HostEndpoint { Label = "LAN", Address = "192.168.8.142", Port = 22, Priority = 0 },
                new HostEndpoint { Label = "Tailscale", Address = "100.88.12.4", Port = 22, Priority = 1 }
            ],
            Profile = new HostProfile
            {
                Hardware = "RTX 5090 32GB · 24C", Purpose = "Inference & Model Training",
                OsHint = "Ubuntu 26.04.1 LTS", WorkDir = "/srv/vllm",
                Cautions = ["禁止重启宿主机，当前运行夜间微调任务"],
                Workspaces = [new HostWorkspace { Name = "vllm-infer", Root = "/srv/vllm" }]
            },
            SecurityPolicy = new HostSecurityPolicyModel
            {
                AllowedWritePaths = ["/srv/vllm"],
                DenyPaths = ["/srv/vllm/.env"],
                CountdownSecs = 10
            }
        };

        var snap = new HostSnapshot
        {
            HostId = host.Id, HostName = host.Name, Reachable = true,
            ActiveEndpoint = new EndpointHit { Label = "LAN", Address = "192.168.8.142", Port = 22, RttMs = 14 },
            System = new SystemInfo { OsName = "Ubuntu 26.04.1 LTS", Arch = "x86_64", Kernel = "6.11.0-generic", CpuModel = "Ryzen 9 9950X", CpuCores = 24, UptimeSecs = 824100 },
            CpuPercent = 28.4,
            Memory = new UsageBytes { UsedBytes = 19_800_000_000, TotalBytes = 64_424_509_440, Percent = 30.7 },
            Disks =
            [
                new DiskUsage { Mount = "/", UsedBytes = 612_000_000_000, TotalBytes = 1_000_000_000_000, Percent = 61.2 },
                new DiskUsage { Mount = "/data", UsedBytes = 1_420_000_000_000, TotalBytes = 4_000_000_000_000, Percent = 35.5 }
            ],
            Gpus = [new GpuUsage { Name = "RTX 5090", UtilizationPercent = 42, TemperatureC = 54, MemoryUsedMb = 11240, MemoryTotalMb = 32607 }],
            Network = new NetworkThroughput { RxBytesPerSec = 18_400_000, TxBytesPerSec = 4_250_000, RxBytesTotal = 148_200_000_000, TxBytesTotal = 62_800_000_000 },
            Containers =
            [
                new ContainerSummary { Id = "c1", Name = "vllm-api", Image = "vllm/vllm-openai:latest", State = "running", Status = "Up 3 days", CpuPercent = 12.4 },
                new ContainerSummary { Id = "c2", Name = "eval-worker", Image = "python:3.12", State = "exited", Status = "Exited (1) 2h ago" }
            ]
        };

        var services = new HostServicesReport
        {
            HostId = host.Id, HostName = host.Name, SampledAt = "2026-12-23T12:00:00Z",
            Managers = ["systemd"],
            Summary = new HostServicesSummary { Total = 2, Running = 1, Failed = 1, AutoStartEnabled = 2, AutoStartInactive = 1 },
            Services =
            [
                new HostServiceEntry { Name = "docker.service", Manager = "systemd", Scope = "system", State = "running", AutoStart = true, Pid = 1142, Description = "Docker Application Container Engine" },
                new HostServiceEntry { Name = "vllm-proxy.service", Manager = "systemd", Scope = "system", State = "failed", AutoStart = true, Description = "vLLM Reverse Proxy" }
            ]
        };

        var rules = new List<PolicyRuleItem>
        {
            new() { Id = "r-1", Pattern = "docker compose ps", Effect = "allow", Scope = PolicyScopeModel.ForHost(host.Name), Reason = "日常巡检" }
        };

        return (host, snap, services, rules);
    }

    private static T? FindByAutomationId<T>(DependencyObject root, string automationId) where T : DependencyObject
        => CollectDescendants<T>(root).FirstOrDefault(el => AutomationProperties.GetAutomationId(el) == automationId);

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
