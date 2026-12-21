using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using Portico.Windows.Controls;
using Portico.Windows.Models;
using Portico.Windows.Services;

namespace Portico.Windows.Views;

public partial class HostDetailView : UserControl
{
    private DaemonClient? _client;
    private HostItem? _host;
    private string? _lastHostId;
    private List<HostItem> _allHosts = new();
    private FingerprintMismatchInfo? _mismatch;
    private HostItem? _matchedSibling;
    private bool _specsExpanded;
    private readonly Dictionary<string, HostServicesReport> _servicesCache = new();
    private readonly HashSet<string> _servicesLoading = new();
    private readonly Dictionary<string, string> _servicesErrors = new();

    public event Action<HostItem>? AuthRequested;
    public event Action<HostItem>? AuthResolvedRequested;
    public event Action<HostItem>? VaultUnlockRequested;
    public event Action<HostItem>? ProbeEndpointsRequested;
    public event Action<HostItem, string>? LockEndpointRequested;
    public event Action<HostItem, string, string>? CloneForFingerprintRequested;
    public event Action<HostItem, string>? TrustFingerprintRequested;
    public event Action<string>? SwitchHostRequested;
    public event Action<HostItem, string, string>? AddWorkspaceRequested;
    public event Action<HostItem, string>? RemoveWorkspaceRequested;
    public event Action<HostItem, string>? LaunchWorkspaceTerminalRequested;
    public event Action<string>? ToastRequested;

    public HostDetailView()
    {
        InitializeComponent();
    }

    public void Attach(DaemonClient client) => _client = client;

    public void UpdateHost(HostItem? host, HostSnapshot? snap, List<HostItem>? allHosts = null)
    {
        bool switchedHost = host is not null && !string.Equals(_lastHostId, host.Id, StringComparison.OrdinalIgnoreCase);
        _host = host;
        _lastHostId = host?.Id;
        if (allHosts is not null) _allHosts = allHosts;
        if (host is null) return;

        if (switchedHost)
        {
            GuidancePasswordBox.Clear();
            TxtGuidanceInlineError.Text = "";
            TxtGuidanceInlineError.Visibility = Visibility.Collapsed;
        }

        RenderAlerts(host, snap);
        RenderSpecsCard(host, snap);
        RenderTelemetryRings(snap);
        RenderDisks(snap);
        RenderProfileAndWorkspaces(host);
        RenderEndpoints(host, snap);
        RenderServices(host, snap);
        if (snap?.Reachable == true && !_servicesCache.ContainsKey(host.Id) && !_servicesLoading.Contains(host.Id))
        {
            _ = FetchHostServicesAsync(host, silent: true);
        }
    }

    private void RenderAlerts(HostItem host, HostSnapshot? snap)
    {
        _mismatch = FingerprintMismatchInfo.Parse(snap?.Error);
        if (snap?.AuthGuidance is not null)
        {
            var g = snap.AuthGuidance;
            FingerprintCard.Visibility = Visibility.Collapsed;
            ErrorBanner.Visibility = Visibility.Collapsed;
            AuthGuidanceCard.Visibility = Visibility.Visible;

            string target = $"{host.Username}@{DisplayFormatters.PrimaryEndpointLabel(host)}";
            IconGuidance.Kind = g.VaultLocked ? "Lock" : "Key";
            TxtGuidanceTitle.Text = g.VaultLocked ? "密钥库已锁定，解锁后可自动连接" : $"需要验证身份 · {target}";
            TxtGuidanceSummary.Text = DisplayFormatters.FormatAuthGuidanceSummary(g);
            BtnGuidanceUnlockVault.Visibility = g.VaultLocked ? Visibility.Visible : Visibility.Collapsed;
            BtnGuidanceOnePassword.Visibility = g.OnePasswordAgentAvailable ? Visibility.Visible : Visibility.Collapsed;
            DotGuidanceOpMatched.Visibility = g.OnePasswordKeyMatched ? Visibility.Visible : Visibility.Collapsed;
            TxtGuidanceOnePassword.Text = g.OnePasswordKeyMatched
                ? "使用 1Password 匹配密钥授权连接"
                : "使用 1Password SSH Agent 授权连接";
            return;
        }

        AuthGuidanceCard.Visibility = Visibility.Collapsed;
        if (_mismatch is not null)
        {
            ErrorBanner.Visibility = Visibility.Collapsed;
            FingerprintCard.Visibility = Visibility.Visible;
            _matchedSibling = _allHosts.FirstOrDefault(h =>
                h.Id != host.Id &&
                string.Equals(h.Fingerprint, _mismatch.Actual, StringComparison.OrdinalIgnoreCase));

            if (_matchedSibling is not null)
            {
                TxtFpTitle.Text = $"此 IP 当前对应已登记设备「{_matchedSibling.Name}」";
                TxtFpHint.Text = $"远端指纹与「{_matchedSibling.Name}」一致，两台设备按 SSH 指纹隔离互不干扰。";
                TxtFpValues.Text = $"当前指纹: {_mismatch.Actual}";
                BtnSwitchSibling.Content = $"切换到 {_matchedSibling.Name}";
                BtnSwitchSibling.Visibility = Visibility.Visible;
                FpActionBar.Visibility = Visibility.Collapsed;
            }
            else
            {
                TxtFpTitle.Text = $"检测到同 IP 不同设备（{DisplayFormatters.PrimaryEndpointLabel(host)}）";
                TxtFpHint.Text = "可另存为独立设备以兼容多地点同网段场景；如刚重装系统则可信任新指纹。";
                TxtFpValues.Text = $"预期指纹: {_mismatch.Expected}\r\n实际指纹: {_mismatch.Actual}";
                FpNewNameBox.Text = $"{host.Name}-2";
                BtnSwitchSibling.Visibility = Visibility.Collapsed;
                FpActionBar.Visibility = Visibility.Visible;
            }
        }
        else
        {
            FingerprintCard.Visibility = Visibility.Collapsed;
            if (!string.IsNullOrWhiteSpace(snap?.Error))
            {
                ErrorBanner.Visibility = Visibility.Visible;
                TxtError.Text = snap.Error;
            }
            else
            {
                ErrorBanner.Visibility = Visibility.Collapsed;
            }
        }
    }

    private void RenderSpecsCard(HostItem host, HostSnapshot? snap)
    {
        var sys = snap?.System;
        var gpus = snap?.Gpus ?? [];
        var memTotal = snap?.Memory?.TotalBytes;

        var chips = new List<string>();
        if (!string.IsNullOrWhiteSpace(sys?.OsName)) chips.Add(sys.OsName);
        else if (!string.IsNullOrWhiteSpace(host.Profile.OsHint)) chips.Add(host.Profile.OsHint);
        if (sys?.CpuCores is not null) chips.Add($"{sys.CpuCores} 核");
        if (memTotal is > 0) chips.Add($"{DisplayFormatters.FormatBytes(memTotal.Value)} 内存");
        if (gpus.Count > 0) chips.Add(gpus[0].Name);

        SpecsCard.Visibility = chips.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        TxtSpecSummary.Text = _specsExpanded ? "" : string.Join(" · ", chips);
        TxtSpecUptime.Text = sys?.UptimeSecs is not null ? $"已运行 {DisplayFormatters.FormatUptime(sys.UptimeSecs)}" : "";
        SpecsExpandedBody.Visibility = _specsExpanded ? Visibility.Visible : Visibility.Collapsed;
        IconSpecChevron.Kind = _specsExpanded ? "ChevronDown" : "ChevronRight";
        TxtSpecToggleLabel.Text = _specsExpanded ? "收起" : "展开";

        SpecsRowsPanel.Children.Clear();
        if (!string.IsNullOrWhiteSpace(sys?.OsName))
        {
            string extra = string.Join(" · ", new[] { sys.Arch, sys.Kernel }.Where(s => !string.IsNullOrWhiteSpace(s)));
            AddCopyableSpecRow("系统", string.IsNullOrEmpty(extra) ? sys.OsName : $"{sys.OsName}（{extra}）");
        }
        if (!string.IsNullOrWhiteSpace(sys?.CpuModel) || sys?.CpuCores is not null)
        {
            string cpuText = !string.IsNullOrWhiteSpace(sys?.CpuModel)
                ? $"{sys.CpuModel}{(sys.CpuCores is not null ? $" · {sys.CpuCores} 核" : "")}"
                : $"{sys!.CpuCores} 核";
            AddCopyableSpecRow("处理器", cpuText);
        }
        if (gpus.Count > 0)
        {
            string gpuDesc = string.Join(" / ", gpus.Select(g =>
                g.MemoryTotalMb is > 0 ? $"{g.Name}（{g.MemoryTotalMb.Value / 1024.0:F1}G 显存）" : g.Name));
            AddCopyableSpecRow("显卡", gpuDesc);
        }
        if (memTotal is > 0)
            AddCopyableSpecRow("物理内存", DisplayFormatters.FormatBytes(memTotal.Value), mono: true);
    }

    private void AddCopyableSpecRow(string label, string value, bool mono = false)
    {
        var row = new Border { CornerRadius = new CornerRadius(6), Padding = new Thickness(6, 5, 6, 5), Cursor = Cursors.Hand, Background = Brushes.Transparent };
        var dp = new DockPanel();
        var lbl = new System.Windows.Controls.TextBlock { Text = label, Width = 68, FontSize = 12, Foreground = (Brush)FindResource("TextMutedBrush") };
        DockPanel.SetDock(lbl, Dock.Left);
        dp.Children.Add(lbl);
        dp.Children.Add(new System.Windows.Controls.TextBlock
        {
            Text = value,
            FontSize = 12,
            FontFamily = (FontFamily)FindResource(mono ? "MonoFont" : "UiFont"),
            Foreground = (Brush)FindResource("TextPrimaryBrush"),
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        row.Child = dp;
        row.MouseEnter += (_, _) => row.Background = (Brush)FindResource("NavHoverBrush");
        row.MouseLeave += (_, _) => row.Background = Brushes.Transparent;
        row.MouseLeftButtonDown += (_, _) =>
        {
            Clipboard.SetText(value);
            ToastRequested?.Invoke($"已复制{label}");
        };
        SpecsRowsPanel.Children.Add(row);
    }

    private void RenderTelemetryRings(HostSnapshot? snap)
    {
        var gpu = snap?.Gpus.FirstOrDefault();
        double? cpuR = snap?.CpuPercent is not null ? snap.CpuPercent.Value / 100.0 : null;
        double? gpuR = gpu?.UtilizationPercent is not null ? gpu.UtilizationPercent.Value / 100.0 : null;
        RingCompute.PrimaryProgress = cpuR;
        RingCompute.SecondaryProgress = gpuR;
        TxtComputeTitle.Text = gpu is not null ? "CPU / GPU" : "CPU 负载";
        ComputeLegendPanel.Children.Clear();
        ComputeLegendPanel.Children.Add(BuildLegendLine(
            cpuR.HasValue ? UsageBrush(cpuR.Value, false) : (Brush)FindResource("RingTrackBrush"),
            snap?.CpuPercent is not null
                ? $"CPU {snap.CpuPercent:F1}%{(snap.System?.CpuCores is not null ? $" · {snap.System.CpuCores}核" : "")}"
                : "CPU -"));
        if (gpu is not null)
        {
            string util = gpu.UtilizationPercent is not null ? $"{gpu.UtilizationPercent:F0}%" : "-";
            string temp = gpu.TemperatureC is not null ? $" · {gpu.TemperatureC:F0}°C" : "";
            ComputeLegendPanel.Children.Add(BuildLegendLine(
                UsageBrush(gpuR ?? 0, isSecondary: true), $"GPU {util}{temp}"));
        }

        double? ramR = snap?.Memory is { TotalBytes: > 0 } m ? (double)m.UsedBytes / m.TotalBytes : null;
        double? vramR = gpu is { MemoryUsedMb: not null, MemoryTotalMb: > 0 }
            ? (double)gpu.MemoryUsedMb.Value / gpu.MemoryTotalMb.Value
            : null;
        RingMemory.PrimaryProgress = ramR;
        RingMemory.SecondaryProgress = vramR;
        TxtMemoryTitle.Text = vramR.HasValue ? "内存 / 显存" : "内存";
        MemoryLegendPanel.Children.Clear();
        MemoryLegendPanel.Children.Add(BuildLegendLine(
            ramR.HasValue ? UsageBrush(ramR.Value, false) : (Brush)FindResource("RingTrackBrush"),
            snap?.Memory is not null
                ? $"内存 {DisplayFormatters.FormatBytes(snap.Memory.UsedBytes)} / {DisplayFormatters.FormatBytes(snap.Memory.TotalBytes)}"
                : "内存 -"));
        if (gpu is { MemoryUsedMb: not null, MemoryTotalMb: > 0 } && vramR.HasValue)
        {
            MemoryLegendPanel.Children.Add(BuildLegendLine(
                UsageBrush(vramR.Value, isSecondary: true),
                $"显存 {gpu.MemoryUsedMb.Value / 1024.0:F1}G / {gpu.MemoryTotalMb.Value / 1024.0:F1}G"));
        }

        var disks = (snap?.Disks ?? []).Where(d => !d.Mount.StartsWith("/boot/efi", StringComparison.OrdinalIgnoreCase)).ToList();
        ulong totalDisk = disks.Aggregate(0UL, (acc, d) => acc + d.TotalBytes);
        ulong usedDisk = disks.Aggregate(0UL, (acc, d) => acc + d.UsedBytes);
        ulong freeDisk = totalDisk > usedDisk ? totalDisk - usedDisk : 0UL;
        double? diskR = totalDisk > 0 ? (double)usedDisk / totalDisk : null;
        RingStorage.PrimaryProgress = diskR;
        TxtStorageTitle.Text = disks.Count > 1 ? $"总存储（{disks.Count} 盘）" : "存储空间";
        StorageLegendPanel.Children.Clear();
        if (totalDisk > 0 && diskR.HasValue)
        {
            StorageLegendPanel.Children.Add(BuildLegendLine(DiskBrush(diskR.Value), $"已用 {DisplayFormatters.FormatBytes(usedDisk)} / {DisplayFormatters.FormatBytes(totalDisk)}"));
            StorageLegendPanel.Children.Add(BuildLegendLine((Brush)FindResource("RingTrackBrush"), $"可用 {DisplayFormatters.FormatBytes(freeDisk)}"));
        }
        else
        {
            StorageLegendPanel.Children.Add(BuildLegendLine((Brush)FindResource("RingTrackBrush"), "磁盘 -"));
        }

        // Multi-GPU breakdown when >= 2 GPUs are present
        MultiGpuPanel.Children.Clear();
        if (snap?.Gpus is { Count: >= 2 } multiGpus)
        {
            MultiGpuSection.Visibility = Visibility.Visible;
            TxtMultiGpuHeader.Text = $"多卡 GPU 明细（{multiGpus.Count} 张）";
            for (int gi = 0; gi < multiGpus.Count; gi++)
            {
                var g = multiGpus[gi];
                double? gVram = (g.MemoryUsedMb is not null && g.MemoryTotalMb is > 0)
                    ? (double)g.MemoryUsedMb.Value / g.MemoryTotalMb.Value
                    : null;
                var row = new DockPanel { Margin = new Thickness(0, 0, 0, gi == multiGpus.Count - 1 ? 0 : 8) };
                var metrics = new TextBlock
                {
                    Text = $"利用 {(g.UtilizationPercent is not null ? $"{g.UtilizationPercent:F0}%" : "-")} · 显存 {(gVram.HasValue ? $"{g.MemoryUsedMb / 1024.0:F1}/{g.MemoryTotalMb / 1024.0:F1}G" : "-")} · 温度 {(g.TemperatureC is not null ? $"{g.TemperatureC:F0}°C" : "-")}",
                    FontFamily = (FontFamily)FindResource("MonoFont"),
                    FontSize = 11.5,
                    Foreground = (Brush)FindResource("TextSecondaryBrush"),
                    VerticalAlignment = VerticalAlignment.Center
                };
                DockPanel.SetDock(metrics, Dock.Right);
                row.Children.Add(metrics);
                row.Children.Add(new TextBlock
                {
                    Text = $"GPU #{gi} · {g.Name}",
                    FontSize = 12,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = (Brush)FindResource("TextPrimaryBrush"),
                    VerticalAlignment = VerticalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis
                });
                MultiGpuPanel.Children.Add(row);
            }
        }
        else
        {
            MultiGpuSection.Visibility = Visibility.Collapsed;
        }

        // Live Network Bandwidth Strip (matches macOS HostTelemetrySection)
        if (snap?.Network is not null)
        {
            TelemetryNetStrip.Visibility = Visibility.Visible;
            TxtNetRxSpeed.Text = DisplayFormatters.FormatNetworkSpeed(snap.Network.RxBytesPerSec);
            TxtNetTxSpeed.Text = DisplayFormatters.FormatNetworkSpeed(snap.Network.TxBytesPerSec);
            TxtNetTotals.Text = $"累计 ↓{DisplayFormatters.FormatBytes(snap.Network.RxBytesTotal)} · ↑{DisplayFormatters.FormatBytes(snap.Network.TxBytesTotal)}";
        }
        else
        {
            TelemetryNetStrip.Visibility = Visibility.Collapsed;
        }
    }

    private StackPanel BuildLegendLine(Brush dotBrush, string text)
    {
        var sp = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 3) };
        sp.Children.Add(new Ellipse { Width = 6, Height = 6, Fill = dotBrush, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) });
        sp.Children.Add(new System.Windows.Controls.TextBlock
        {
            Text = text,
            FontSize = 12,
            FontFamily = (FontFamily)FindResource("MonoFont"),
            Foreground = (Brush)FindResource("TextSecondaryBrush"),
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        return sp;
    }

    private void RenderDisks(HostSnapshot? snap)
    {
        DisksPanel.Children.Clear();
        var disks = (snap?.Disks ?? []).Where(d => !d.Mount.StartsWith("/boot/efi", StringComparison.OrdinalIgnoreCase)).ToList();
        if (disks.Count == 0)
        {
            DisksSection.Visibility = Visibility.Collapsed;
            return;
        }
        DisksSection.Visibility = Visibility.Visible;
        TxtDisksHeader.Text = $"磁盘与外置存储（{disks.Count}）";

        foreach (var d in disks)
        {
            ulong free = d.TotalBytes > d.UsedBytes ? d.TotalBytes - d.UsedBytes : 0UL;
            double ratio = d.Percent / 100.0;
            var sp = new StackPanel { Margin = new Thickness(0, 0, 0, 10) };
            var top = new DockPanel { Margin = new Thickness(0, 0, 0, 4) };
            var right = new System.Windows.Controls.TextBlock
            {
                Text = $"{DisplayFormatters.FormatBytes(d.UsedBytes)} / {DisplayFormatters.FormatBytes(d.TotalBytes)} · 可用 {DisplayFormatters.FormatBytes(free)} ({d.Percent:F0}%)",
                FontSize = 11.5,
                FontFamily = (FontFamily)FindResource("MonoFont"),
                Foreground = (Brush)FindResource("TextSecondaryBrush")
            };
            DockPanel.SetDock(right, Dock.Right);
            top.Children.Add(right);
            top.Children.Add(new System.Windows.Controls.TextBlock
            {
                Text = d.Mount,
                FontSize = 12,
                FontFamily = (FontFamily)FindResource("MonoFont"),
                FontWeight = FontWeights.Medium,
                Foreground = (Brush)FindResource("TextPrimaryBrush")
            });
            sp.Children.Add(top);
            sp.Children.Add(new ProgressBar
            {
                Style = (Style)FindResource("ModernProgressBar"),
                Foreground = DiskBrush(ratio),
                Maximum = 100,
                Value = Math.Clamp(d.Percent, 0, 100)
            });
            DisksPanel.Children.Add(sp);
        }
    }

    private void RenderProfileAndWorkspaces(HostItem host)
    {
        ProfilePanel.Children.Clear();
        if (!string.IsNullOrWhiteSpace(host.ProxyJump))
            AddKeyValue(ProfilePanel, "跳板机", host.ProxyJump, mono: true);
        if (!string.IsNullOrWhiteSpace(host.Profile.Hardware)) AddKeyValue(ProfilePanel, "硬件", host.Profile.Hardware);
        if (!string.IsNullOrWhiteSpace(host.Profile.Purpose)) AddKeyValue(ProfilePanel, "用途", host.Profile.Purpose);
        if (!string.IsNullOrWhiteSpace(host.Profile.WorkDir)) AddKeyValue(ProfilePanel, "工作目录", host.Profile.WorkDir, mono: true);
        if (!string.IsNullOrWhiteSpace(host.Profile.Notes)) AddKeyValue(ProfilePanel, "备注", host.Profile.Notes);
        if (ProfilePanel.Children.Count == 0)
        {
            ProfilePanel.Children.Add(new System.Windows.Controls.TextBlock
            {
                Text = "点击顶部「编辑」可补充硬件型号、工作目录与安全禁忌，AI 接入时会自动读取这些上下文。",
                FontSize = 12,
                Foreground = (Brush)FindResource("TextMutedBrush"),
                TextWrapping = TextWrapping.Wrap
            });
        }

        WorkspacesPanel.Children.Clear();
        foreach (var c in host.Profile.Cautions)
        {
            WorkspacesPanel.Children.Add(new Border
            {
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(10, 7, 10, 7),
                Margin = new Thickness(0, 4, 0, 6),
                Background = (Brush)FindResource("WarningSoftBrush"),
                Child = new System.Windows.Controls.TextBlock
                {
                    Text = $"⚠ {c}",
                    FontSize = 11.5,
                    Foreground = (Brush)FindResource("WarningBrush"),
                    TextWrapping = TextWrapping.Wrap
                }
            });
        }
        foreach (var ws in host.Profile.Workspaces)
        {
            var dp = new DockPanel { Margin = new Thickness(0, 4, 0, 4) };
            var btns = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            var btnTerm = new System.Windows.Controls.Button { Content = "终端", Style = (Style)FindResource("SecondaryButton"), Padding = new Thickness(8, 2.5, 8, 2.5), FontSize = 11, Margin = new Thickness(0, 0, 5, 0) };
            btnTerm.Click += (_, _) => LaunchWorkspaceTerminalRequested?.Invoke(host, ws.Root);
            var btnRem = new System.Windows.Controls.Button { Content = "移除", Style = (Style)FindResource("SecondaryButton"), Padding = new Thickness(7, 2.5, 7, 2.5), FontSize = 10.5 };
            btnRem.Click += (_, _) => RemoveWorkspaceRequested?.Invoke(host, ws.Name);
            btns.Children.Add(btnTerm);
            btns.Children.Add(btnRem);
            DockPanel.SetDock(btns, Dock.Right);
            dp.Children.Add(btns);

            var sp = new StackPanel();
            sp.Children.Add(new System.Windows.Controls.TextBlock { Text = ws.Name, FontSize = 12, FontWeight = FontWeights.SemiBold, Foreground = (Brush)FindResource("TextPrimaryBrush") });
            sp.Children.Add(new System.Windows.Controls.TextBlock { Text = ws.Root, FontSize = 11, FontFamily = (FontFamily)FindResource("MonoFont"), Foreground = (Brush)FindResource("TextMutedBrush"), TextTrimming = TextTrimming.CharacterEllipsis });
            dp.Children.Add(sp);
            WorkspacesPanel.Children.Add(dp);
        }
    }

    private void RenderEndpoints(HostItem host, HostSnapshot? snap)
    {
        TxtHostFingerprint.Text = string.IsNullOrWhiteSpace(host.Fingerprint) ? "" : host.Fingerprint;
        TxtHostFingerprint.Visibility = string.IsNullOrWhiteSpace(host.Fingerprint) ? Visibility.Collapsed : Visibility.Visible;
        EndpointsPanel.Children.Clear();

        foreach (var ep in host.Endpoints.OrderBy(e => e.Priority))
        {
            bool active = snap?.ActiveEndpoint?.Label == ep.Label && snap?.ActiveEndpoint?.Address == ep.Address;
            var rowBorder = new Border
            {
                CornerRadius = new CornerRadius(9),
                Padding = new Thickness(12, 9, 12, 9),
                Margin = new Thickness(0, 0, 0, 7),
                Background = (Brush)FindResource("SurfaceAltBgBrush")
            };

            var dock = new DockPanel();
            var right = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            if (active && snap?.ActiveEndpoint is not null)
            {
                right.Children.Add(new System.Windows.Controls.TextBlock
                {
                    Text = $"已命中 · {snap.ActiveEndpoint.RttMs}ms",
                    FontSize = 10.5,
                    FontWeight = FontWeights.Medium,
                    FontFamily = (FontFamily)FindResource("MonoFont"),
                    Foreground = LatencyBrush(snap.ActiveEndpoint.RttMs),
                    Margin = new Thickness(0, 0, 8, 0),
                    VerticalAlignment = VerticalAlignment.Center
                });
            }
            var btnCopySsh = new System.Windows.Controls.Button
            {
                Content = "SSH",
                ToolTip = "复制该入口的 SSH 命令（多入口/同 IP 自动隔离 known_hosts）",
                Style = (Style)FindResource("SecondaryButton"),
                Padding = new Thickness(7, 2.5, 7, 2.5),
                FontSize = 10.5,
                Margin = new Thickness(0, 0, 5, 0)
            };
            btnCopySsh.Click += (_, _) =>
            {
                string cmd = DisplayFormatters.FormatSshCommand(host, snap, _allHosts, ep);
                Clipboard.SetText(cmd);
                ToastRequested?.Invoke($"已复制：{cmd}");
            };
            right.Children.Add(btnCopySsh);

            var btnLock = new System.Windows.Controls.Button
            {
                Content = ep.Locked ? "解锁" : "锁定",
                Style = (Style)FindResource("SecondaryButton"),
                Padding = new Thickness(8, 2.5, 8, 2.5),
                FontSize = 11
            };
            btnLock.Click += (_, _) => LockEndpointRequested?.Invoke(host, ep.Label);
            right.Children.Add(btnLock);
            DockPanel.SetDock(right, Dock.Right);
            dock.Children.Add(right);

            var left = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            left.Children.Add(new Ellipse
            {
                Width = 6.5, Height = 6.5, Margin = new Thickness(0, 0, 8, 0),
                Fill = active ? (Brush)FindResource("SuccessBrush") : (Brush)FindResource("TextMutedBrush")
            });
            left.Children.Add(new System.Windows.Controls.TextBlock
            {
                Text = ep.Label, FontWeight = FontWeights.Medium, FontSize = 12,
                Foreground = (Brush)FindResource("TextPrimaryBrush"), Margin = new Thickness(0, 0, 8, 0)
            });
            left.Children.Add(new System.Windows.Controls.TextBlock
            {
                Text = $"{ep.Address}:{ep.Port}", FontSize = 11.5, FontFamily = (FontFamily)FindResource("MonoFont"),
                Foreground = (Brush)FindResource("TextSecondaryBrush")
            });
            dock.Children.Add(left);
            rowBorder.Child = dock;
            EndpointsPanel.Children.Add(rowBorder);
        }
    }

    private void AddKeyValue(Panel panel, string key, string value, bool mono = false)
    {
        var dp = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
        var k = new System.Windows.Controls.TextBlock { Text = key, Width = 64, FontSize = 12, Foreground = (Brush)FindResource("TextMutedBrush") };
        DockPanel.SetDock(k, Dock.Left);
        dp.Children.Add(k);
        dp.Children.Add(new System.Windows.Controls.TextBlock
        {
            Text = value,
            FontSize = 12,
            FontFamily = (FontFamily)FindResource(mono ? "MonoFont" : "UiFont"),
            Foreground = (Brush)FindResource("TextPrimaryBrush"),
            TextWrapping = TextWrapping.Wrap
        });
        panel.Children.Add(dp);
    }

    private Brush UsageBrush(double ratio, bool isSecondary)
        => (Brush)FindResource(ratio >= 0.88 ? "DangerBrush" : ratio >= 0.70 ? "WarningBrush" : (isSecondary ? "GpuAccentBrush" : "SuccessBrush"));

    private Brush DiskBrush(double ratio)
        => (Brush)FindResource(ratio >= 0.90 ? "DangerBrush" : ratio >= 0.80 ? "WarningBrush" : "SuccessBrush");

    private Brush LatencyBrush(int rttMs)
        => (Brush)FindResource(rttMs >= 300 ? "DangerBrush" : rttMs >= 100 ? "WarningBrush" : "SuccessBrush");

    private void OnToggleSpecsClick(object sender, MouseButtonEventArgs e)
    {
        _specsExpanded = !_specsExpanded;
        if (_host is not null)
        {
            SpecsExpandedBody.Visibility = _specsExpanded ? Visibility.Visible : Visibility.Collapsed;
            IconSpecChevron.Kind = _specsExpanded ? "ChevronDown" : "ChevronRight";
            TxtSpecToggleLabel.Text = _specsExpanded ? "收起" : "展开";
        }
    }

    private void OnAuthClick(object sender, RoutedEventArgs e) { if (_host is not null) AuthRequested?.Invoke(_host); }
    private void OnGuidanceRetryClick(object sender, RoutedEventArgs e) { if (_host is not null) AuthResolvedRequested?.Invoke(_host); }
    private void OnGuidanceUnlockVaultClick(object sender, RoutedEventArgs e) { if (_host is not null) VaultUnlockRequested?.Invoke(_host); }

    private void OnGuidancePasswordChanged(object sender, RoutedEventArgs e)
    {
        string pw = GuidancePasswordBox.Password;
        bool edge = pw.Length > 0 && (char.IsWhiteSpace(pw[0]) || char.IsWhiteSpace(pw[^1]));
        TxtGuidanceWhitespaceWarn.Visibility = edge ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnGuidancePasswordKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
            OnGuidancePasswordConnectClick(sender, e);
    }

    private async void OnGuidancePasswordConnectClick(object sender, RoutedEventArgs e)
    {
        if (_host is null || _client is null) return;
        string pwd = GuidancePasswordBox.Password;
        if (string.IsNullOrEmpty(pwd))
        {
            TxtGuidanceInlineError.Text = "请输入登录密码";
            TxtGuidanceInlineError.Visibility = Visibility.Visible;
            return;
        }
        BtnGuidanceLogin.IsEnabled = false;
        BtnGuidanceLogin.Content = "连接中…";
        TxtGuidanceInlineError.Visibility = Visibility.Collapsed;
        try
        {
            await _client.CallRawAsync("host.connect_with_password", new Dictionary<string, object?>
            {
                ["host"] = _host.Id,
                ["password"] = pwd,
                ["save_mode"] = ChkGuidanceEnrollKey.IsChecked == true ? "enroll_key" : "save_password"
            }, TimeSpan.FromSeconds(35));
            GuidancePasswordBox.Clear();
            TxtGuidanceWhitespaceWarn.Visibility = Visibility.Collapsed;
            ToastRequested?.Invoke($"已通过身份验证并连接「{_host.Name}」");
            AuthResolvedRequested?.Invoke(_host);
        }
        catch (Exception ex)
        {
            TxtGuidanceInlineError.Text = ex.Message;
            TxtGuidanceInlineError.Visibility = Visibility.Visible;
        }
        finally
        {
            BtnGuidanceLogin.IsEnabled = true;
            BtnGuidanceLogin.Content = "验证并连接";
        }
    }

    private async void OnGuidanceOnePasswordClick(object sender, RoutedEventArgs e)
    {
        if (_host is null || _client is null) return;
        BtnGuidanceOnePassword.IsEnabled = false;
        TxtGuidanceOnePassword.Text = "正在等待 1Password 授权…";
        TxtGuidanceInlineError.Visibility = Visibility.Collapsed;
        try
        {
            var res = await _client.CallRawAsync("host.auto_auth", new Dictionary<string, object?>
            {
                ["host"] = _host.Id,
                ["allow_interactive_agent"] = true,
                ["auto_bind"] = true,
                ["enroll_dedicated_key"] = ChkGuidanceEnrollKey.IsChecked == true,
                ["trust_new_fingerprint"] = true
            }, TimeSpan.FromSeconds(60));
            bool ok = res?["authenticated"]?.GetValue<bool>() == true;
            if (ok)
            {
                ToastRequested?.Invoke($"已通过 1Password 验证并连接「{_host.Name}」");
                AuthResolvedRequested?.Invoke(_host);
            }
            else
            {
                string err = res?["error"]?.GetValue<string>()
                    ?? res?["guidance"]?["summary"]?.GetValue<string>()
                    ?? "1Password 授权未匹配或已取消";
                TxtGuidanceInlineError.Text = err;
                TxtGuidanceInlineError.Visibility = Visibility.Visible;
            }
        }
        catch (Exception ex)
        {
            TxtGuidanceInlineError.Text = ex.Message;
            TxtGuidanceInlineError.Visibility = Visibility.Visible;
        }
        finally
        {
            BtnGuidanceOnePassword.IsEnabled = true;
            TxtGuidanceOnePassword.Text = "使用 1Password 授权连接";
        }
    }

    private void OnProbeEndpointsClick(object sender, RoutedEventArgs e) { if (_host is not null) ProbeEndpointsRequested?.Invoke(_host); }
    private void OnSwitchSiblingClick(object sender, RoutedEventArgs e) { if (_matchedSibling is not null) SwitchHostRequested?.Invoke(_matchedSibling.Id); }

    private void OnCloneFingerprintClick(object sender, RoutedEventArgs e)
    {
        if (_host is null || _mismatch is null) return;
        string name = FpNewNameBox.Text.Trim();
        if (!string.IsNullOrEmpty(name))
            CloneForFingerprintRequested?.Invoke(_host, name, _mismatch.Actual);
    }

    private void OnTrustFingerprintClick(object sender, RoutedEventArgs e)
    {
        if (_host is not null && _mismatch is not null)
            TrustFingerprintRequested?.Invoke(_host, _mismatch.Actual);
    }

    private void OnAddWorkspaceClick(object sender, RoutedEventArgs e)
    {
        if (_host is null) return;
        var nameDlg = new Dialogs.TextPromptDialog("登记工作区", "工作区名称（例如 portico-linux）:");
        if (nameDlg.ShowDialog() != true || string.IsNullOrWhiteSpace(nameDlg.Value)) return;
        var rootDlg = new Dialogs.TextPromptDialog("工作区路径", "远端项目根目录路径:", "/home/dev/app");
        if (rootDlg.ShowDialog() != true || string.IsNullOrWhiteSpace(rootDlg.Value)) return;
        AddWorkspaceRequested?.Invoke(_host, nameDlg.Value.Trim(), rootDlg.Value.Trim());
    }

    private string CurrentServicesFilterMode()
    {
        if (SvcTabAutostart?.IsChecked == true) return "autostart";
        if (SvcTabStarting?.IsChecked == true) return "starting";
        if (SvcTabAll?.IsChecked == true) return "all";
        return "active";
    }

    private async void OnRefreshServicesClick(object sender, RoutedEventArgs e)
    {
        if (_host is not null)
            await FetchHostServicesAsync(_host, silent: false);
    }

    private void OnServicesFilterChanged(object sender, RoutedEventArgs e)
    {
        if (_host is not null)
            RenderServices(_host, null);
    }

    private void OnServicesSearchChanged(object sender, TextChangedEventArgs e)
    {
        if (_host is not null)
            RenderServices(_host, null);
    }

    private async Task FetchHostServicesAsync(HostItem host, bool silent)
    {
        if (_client is null || _servicesLoading.Contains(host.Id)) return;
        _servicesLoading.Add(host.Id);
        _servicesErrors.Remove(host.Id);
        if (_host?.Id == host.Id) RenderServices(host, null);

        try
        {
            var report = await _client.CallAsync<HostServicesReport>("host.services", new Dictionary<string, object?>
            {
                ["host"] = host.Id,
                ["mode"] = "all",
                ["include_system"] = true
            }, TimeSpan.FromSeconds(25));
            _servicesCache[host.Id] = report;
        }
        catch (Exception ex)
        {
            _servicesErrors[host.Id] = ex.Message;
            if (!silent)
                ToastRequested?.Invoke($"服务检测失败：{ex.Message}");
        }
        finally
        {
            _servicesLoading.Remove(host.Id);
            if (_host?.Id == host.Id) RenderServices(host, null);
        }
    }

    private void RenderServices(HostItem host, HostSnapshot? snap)
    {
        if (ServicesListPanel is null) return;
        ServicesListPanel.Children.Clear();

        bool isLoading = _servicesLoading.Contains(host.Id);
        _servicesCache.TryGetValue(host.Id, out var report);
        _servicesErrors.TryGetValue(host.Id, out var err);

        BtnRefreshServices.IsEnabled = !isLoading && (snap is null || snap.Reachable);
        BtnRefreshServices.Content = isLoading ? "检测中…" : (report is null ? "检测服务" : "刷新");

        if (report is null)
        {
            TxtServicesSummary.Text = "";
            TxtServicesAlert.Visibility = Visibility.Collapsed;
            ServicesListPanel.Children.Add(new TextBlock
            {
                Text = isLoading
                    ? "正在检测主机运行服务与开机自启动列表…"
                    : (!string.IsNullOrEmpty(err)
                        ? $"服务检测失败：{err}"
                        : "点击右上角「检测服务」拉取正在启动/运行的服务及自启动列表。"),
                FontSize = 12,
                Foreground = (Brush)FindResource("TextMutedBrush"),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 4, 0, 4)
            });
            return;
        }

        var s = report.Summary;
        TxtServicesSummary.Text = $"运行 {s.Running} · 启动中 {s.Starting} · 异常 {s.Failed} · 自启动 {s.AutoStartEnabled}";
        if (s.Starting > 0 || s.Failed > 0 || s.AutoStartInactive > 0)
        {
            var parts = new List<string>();
            if (s.Starting > 0) parts.Add($"{s.Starting} 个服务正在启动");
            if (s.Failed > 0) parts.Add($"{s.Failed} 个服务启动失败");
            if (s.AutoStartInactive > 0) parts.Add($"{s.AutoStartInactive} 个自启动服务当前未运行");
            TxtServicesAlert.Text = string.Join(" · ", parts);
            TxtServicesAlert.Visibility = Visibility.Visible;
        }
        else
        {
            TxtServicesAlert.Visibility = Visibility.Collapsed;
        }

        string mode = CurrentServicesFilterMode();
        bool includeSystem = ChkServicesIncludeSystem?.IsChecked == true;
        var filtered = report.Filter(mode, includeSystem, ServicesSearchBox?.Text);
        if (filtered.Count == 0)
        {
            ServicesListPanel.Children.Add(new TextBlock
            {
                Text = mode == "starting"
                    ? $"当前没有正在启动或失败的服务（共检测 {s.Total} 项）"
                    : "无匹配服务，可切换筛选页签或勾选「含系统服务」。",
                FontSize = 12,
                Foreground = (Brush)FindResource("TextMutedBrush"),
                Margin = new Thickness(0, 6, 0, 6)
            });
            return;
        }

        foreach (var svc in filtered.Take(35))
        {
            var row = new DockPanel { Margin = new Thickness(0, 4, 0, 4) };
            var rightBadges = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            DockPanel.SetDock(rightBadges, Dock.Right);

            string stateBrushKey = svc.State switch
            {
                "running" => "SuccessBrush",
                "starting" or "stopping" => "WarningBrush",
                "failed" => "DangerBrush",
                _ => "TextMutedBrush"
            };
            rightBadges.Children.Add(new TextBlock
            {
                Text = svc.StateLabel,
                FontSize = 11,
                FontWeight = FontWeights.Medium,
                Foreground = (Brush)FindResource(stateBrushKey),
                Margin = new Thickness(0, 0, 8, 0),
                VerticalAlignment = VerticalAlignment.Center
            });
            rightBadges.Children.Add(new TextBlock
            {
                Text = svc.IsAutoStartInactive ? "自启未运行" : svc.AutoStartLabel,
                FontSize = 11,
                Foreground = (Brush)FindResource(svc.IsAutoStartInactive ? "WarningBrush" : "TextSecondaryBrush"),
                Margin = new Thickness(0, 0, 8, 0),
                VerticalAlignment = VerticalAlignment.Center
            });
            rightBadges.Children.Add(new TextBlock
            {
                Text = svc.Scope == "user" ? $"{svc.Manager}(u)" : svc.Manager,
                FontSize = 10.5,
                FontFamily = (FontFamily)FindResource("MonoFont"),
                Foreground = (Brush)FindResource("TextMutedBrush"),
                VerticalAlignment = VerticalAlignment.Center
            });
            row.Children.Add(rightBadges);

            var leftCol = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            leftCol.Children.Add(new TextBlock
            {
                Text = svc.Pid is not null ? $"{svc.Name}  (PID {svc.Pid})" : svc.Name,
                FontSize = 12,
                FontFamily = (FontFamily)FindResource("MonoFont"),
                Foreground = (Brush)FindResource("TextPrimaryBrush"),
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            string? sub = svc.Description ?? svc.CommandOrPath;
            if (!string.IsNullOrWhiteSpace(sub))
            {
                leftCol.Children.Add(new TextBlock
                {
                    Text = sub,
                    FontSize = 11,
                    Foreground = (Brush)FindResource("TextMutedBrush"),
                    TextTrimming = TextTrimming.CharacterEllipsis
                });
            }
            row.Children.Add(leftCol);
            ServicesListPanel.Children.Add(row);
        }
    }
}
