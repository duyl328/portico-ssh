using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using Portico.Windows.Controls;
using Portico.Windows.Models;

namespace Portico.Windows.Views;

public partial class FleetView : UserControl
{
    private List<HostItem> _hosts = new();
    private Dictionary<string, HostSnapshot> _snapshots = new();
    private bool _listMode;
    private HostMenuCallbacks? _menuCallbacks;

    public event Action<string>? HostSelected;
    public event Action<HostItem>? FilesRequested;
    public event Action<HostItem>? TerminalRequested;
    public event Action<HostItem, string[]>? FilesDroppedOnHost;
    public event Action? AddHostRequested;
    public event Action? ImportSshRequested;
    public event Action? ManageVaultRequested;
    public event Action<HostItem, HostItem>? MergeHostsRequested;

    public void SetHostMenuCallbacks(HostMenuCallbacks callbacks)
    {
        _menuCallbacks = callbacks;
        if (_hosts.Count > 0) RenderHosts();
    }

    public FleetView()
    {
        InitializeComponent();
        SizeChanged += (_, _) => UpdateGridColumns();
        DetectLocalSshConfigForOnboarding();
    }

    public void SetLayoutMode(string mode)
    {
        _listMode = string.Equals(mode, "list", StringComparison.OrdinalIgnoreCase);
        RenderHosts();
    }

    public void UpdateData(List<HostItem> hosts, Dictionary<string, HostSnapshot> snapshots)
    {
        _hosts = hosts;
        _snapshots = snapshots;
        RenderHosts();
    }

    private void UpdateGridColumns()
    {
        if (ActualWidth > 0)
            CardsGrid.Columns = ActualWidth < 760 ? 1 : (ActualWidth > 1360 ? 3 : 2);
    }

    private void DetectLocalSshConfigForOnboarding()
    {
        try
        {
            string path = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh", "config");
            if (File.Exists(path))
            {
                int hostCount = File.ReadLines(path)
                    .Count(l => l.TrimStart().StartsWith("Host ", StringComparison.OrdinalIgnoreCase) && !l.Contains('*'));
                TxtOnboardingSshTitle.Text = hostCount > 0
                    ? $"已自动识别本机 ~/.ssh/config（约 {hostCount} 台主机）"
                    : "已检测到本机 ~/.ssh/config";
            }
        }
        catch { }
    }

    private void RenderHosts()
    {
        CardsGrid.Children.Clear();
        ListPanel.Children.Clear();

        if (_hosts.Count == 0)
        {
            EmptyOnboardingPanel.Visibility = Visibility.Visible;
            PopulatedPanel.Visibility = Visibility.Collapsed;
            return;
        }

        EmptyOnboardingPanel.Visibility = Visibility.Collapsed;
        PopulatedPanel.Visibility = Visibility.Visible;
        RenderMergeSuggestions();
        CardsGrid.Visibility = _listMode ? Visibility.Collapsed : Visibility.Visible;
        ListCard.Visibility = _listMode ? Visibility.Visible : Visibility.Collapsed;
        UpdateGridColumns();

        var ordered = _hosts
            .OrderByDescending(h => _snapshots.TryGetValue(h.Id, out var s) && s.Reachable)
            .ThenBy(h => h.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        for (int i = 0; i < ordered.Count; i++)
        {
            var host = ordered[i];
            _snapshots.TryGetValue(host.Id, out var snap);
            if (_listMode)
            {
                if (i > 0)
                    ListPanel.Children.Add(new Border { Height = 1, Background = (Brush)FindResource("BorderSubtleBrush") });
                ListPanel.Children.Add(BuildCompactRow(host, snap));
            }
            else
            {
                CardsGrid.Children.Add(BuildHostCard(host, snap));
            }
        }
    }

    private void RenderMergeSuggestions()
    {
        MergeSuggestionsPanel.Children.Clear();
        var suggestions = Services.HostMergeHelper.DetectMergeSuggestions(_hosts);
        if (suggestions.Count == 0)
        {
            MergeSuggestionsPanel.Visibility = Visibility.Collapsed;
            return;
        }
        MergeSuggestionsPanel.Visibility = Visibility.Visible;
        foreach (var s in suggestions.Take(3))
        {
            var bar = new Border
            {
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(14, 9, 14, 9),
                Margin = new Thickness(0, 0, 0, 6),
                Background = (Brush)FindResource("AccentSoftBrush"),
                BorderThickness = new Thickness(1),
                BorderBrush = (Brush)FindResource("BorderSubtleBrush")
            };
            var dock = new DockPanel();
            var btn = new Button
            {
                Content = "一键合并入口",
                Style = (Style)FindResource("PrimaryButton"),
                Padding = new Thickness(10, 4, 10, 4),
                FontSize = 11.5,
                Margin = new Thickness(10, 0, 0, 0)
            };
            var primary = s.Primary;
            var secondary = s.Secondary;
            btn.Click += (_, _) => MergeHostsRequested?.Invoke(primary, secondary);
            DockPanel.SetDock(btn, Dock.Right);
            dock.Children.Add(btn);
            dock.Children.Add(new TextBlock
            {
                Text = $"发现同机多入口：{s.Reason} — 可将「{secondary.Name}」的入口合并至「{primary.Name}」实现自动选路",
                FontSize = 12,
                Foreground = (Brush)FindResource("TextPrimaryBrush"),
                VerticalAlignment = VerticalAlignment.Center,
                TextWrapping = TextWrapping.Wrap
            });
            bar.Child = dock;
            MergeSuggestionsPanel.Children.Add(bar);
        }
    }

    private Border BuildHostCard(HostItem host, HostSnapshot? snap)
    {
        bool connected = snap is { Reachable: true } && string.IsNullOrWhiteSpace(snap.Error);
        bool failed = snap is not null && (!snap.Reachable || !string.IsNullOrWhiteSpace(snap.Error));
        int exitedContainers = snap?.Containers.Count(c => !c.State.Equals("running", StringComparison.OrdinalIgnoreCase)) ?? 0;

        var card = new Border
        {
            Style = (Style)FindResource("CardBorder"),
            CornerRadius = new CornerRadius(11),
            Padding = new Thickness(18, 16, 18, 16),
            Margin = new Thickness(0, 0, 14, 14),
            Cursor = Cursors.Hand,
            AllowDrop = true
        };
        if (_menuCallbacks is not null)
            card.ContextMenu = HostContextMenuFactory.Build(this, host, _menuCallbacks);

        var root = new StackPanel();

        // Top Row: OS Badge + Name + RTT + Hardware Pill + Action Buttons
        var topDock = new DockPanel { Margin = new Thickness(0, 0, 0, 16) };

        var rightActions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Top, Opacity = 0.78 };
        card.MouseEnter += (_, _) =>
        {
            card.Background = (Brush)FindResource("SurfaceHoverBrush");
            card.BorderBrush = (Brush)FindResource("BorderStrongBrush");
            rightActions.Opacity = 1.0;
        };
        card.MouseLeave += (_, _) =>
        {
            card.Background = (Brush)FindResource("SurfaceBgBrush");
            card.BorderBrush = (Brush)FindResource("BorderSubtleBrush");
            rightActions.Opacity = 0.78;
        };
        AttachHostFileDrop(card, host, "SurfaceBgBrush", "BorderSubtleBrush");
        if (failed)
        {
            bool isFp = FingerprintMismatchInfo.Parse(snap?.Error) is not null;
            bool needsAuth = snap?.AuthGuidance is not null;
            rightActions.Children.Add(new System.Windows.Controls.TextBlock
            {
                Text = isFp ? "指纹冲突" : (needsAuth ? "需要认证" : "连接失败"),
                FontSize = 11.5,
                FontWeight = FontWeights.Medium,
                Foreground = (Brush)FindResource("WarningBrush"),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 8, 0),
                ToolTip = snap?.AuthGuidance?.Summary ?? snap?.Error
            });
        }
        else if (exitedContainers > 0)
        {
            rightActions.Children.Add(new Border
            {
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(8, 2.5, 8, 2.5),
                Margin = new Thickness(0, 0, 8, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Background = (Brush)FindResource("WarningSoftBrush"),
                Child = new System.Windows.Controls.TextBlock
                {
                    Text = $"{exitedContainers} 容器退出",
                    FontSize = 11,
                    FontWeight = FontWeights.Medium,
                    Foreground = (Brush)FindResource("WarningBrush")
                }
            });
        }

        var btnFiles = BuildSquareIconButton("Folder", $"浏览 {host.Name} 远程文件");
        btnFiles.Margin = new Thickness(0, 0, 6, 0);
        btnFiles.Click += (_, ev) => { ev.Handled = true; FilesRequested?.Invoke(host); };
        rightActions.Children.Add(btnFiles);

        var btnTerm = BuildSquareIconButton("Terminal", $"在内嵌终端连接 {host.Name}");
        btnTerm.Click += (_, ev) => { ev.Handled = true; TerminalRequested?.Invoke(host); };
        rightActions.Children.Add(btnTerm);

        DockPanel.SetDock(rightActions, Dock.Right);
        topDock.Children.Add(rightActions);

        var leftHeader = new StackPanel();
        var titleRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        titleRow.Children.Add(OsBadgeFactory.Create(snap?.System?.OsName ?? host.Profile.OsHint, 18));
        titleRow.Children.Add(new System.Windows.Controls.TextBlock
        {
            Text = host.Name,
            FontSize = 15,
            FontWeight = FontWeights.SemiBold,
            Foreground = (Brush)FindResource("TextPrimaryBrush"),
            Margin = new Thickness(7, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        });

        if (connected && snap?.ActiveEndpoint is not null)
        {
            string routePrefix = snap.ActiveEndpoint.Label.Equals("default", StringComparison.OrdinalIgnoreCase)
                ? ""
                : $"{snap.ActiveEndpoint.Label} ";
            titleRow.Children.Add(new System.Windows.Controls.TextBlock
            {
                Text = $"{routePrefix}{snap.ActiveEndpoint.RttMs}ms",
                FontSize = 11.5,
                FontWeight = FontWeights.Medium,
                FontFamily = (FontFamily)FindResource("MonoFont"),
                Foreground = LatencyBrush(snap.ActiveEndpoint.RttMs),
                Margin = new Thickness(7, 1, 0, 0),
                VerticalAlignment = VerticalAlignment.Center
            });
        }

        if (!string.IsNullOrWhiteSpace(host.Profile.Hardware))
        {
            string shortHw = host.Profile.Hardware.Split('·')[0].Trim();
            titleRow.Children.Add(new Border
            {
                CornerRadius = new CornerRadius(9),
                Padding = new Thickness(7, 1.5, 7, 1.5),
                Margin = new Thickness(7, 0, 0, 0),
                Background = (Brush)FindResource("SurfaceAltBgBrush"),
                Child = new System.Windows.Controls.TextBlock
                {
                    Text = shortHw,
                    FontSize = 11.5,
                    Foreground = (Brush)FindResource("TextSecondaryBrush"),
                    MaxWidth = 115,
                    TextTrimming = TextTrimming.CharacterEllipsis
                }
            });
        }
        leftHeader.Children.Add(titleRow);

        string addrLine = connected && snap?.ActiveEndpoint is not null
            ? $"{host.Username}@{snap.ActiveEndpoint.Address}{(snap.ActiveEndpoint.Port == 22 ? "" : $":{snap.ActiveEndpoint.Port}")}"
            : $"{host.Username}@{DisplayFormatters.PrimaryEndpointLabel(host)}";
        if (!string.IsNullOrWhiteSpace(host.ProxyJump))
            addrLine += $" · 跳板 {host.ProxyJump}";
        leftHeader.Children.Add(new System.Windows.Controls.TextBlock
        {
            Text = addrLine,
            FontSize = 12,
            FontFamily = (FontFamily)FindResource("MonoFont"),
            Foreground = (Brush)FindResource("TextMutedBrush"),
            Margin = new Thickness(0, 3, 8, 0),
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        topDock.Children.Add(leftHeader);
        root.Children.Add(topDock);

        // Signature 4-Column Telemetry Matrix (matches macOS StatusHostCard)
        var telemetryGrid = new UniformGrid { Columns = 4 };

        var firstGpu = snap?.Gpus.FirstOrDefault();
        double? cpuRatio = snap?.CpuPercent is not null ? snap.CpuPercent.Value / 100.0 : null;
        double? gpuRatio = firstGpu?.UtilizationPercent is not null ? firstGpu.UtilizationPercent.Value / 100.0 : null;
        double? ramRatio = snap?.Memory is { TotalBytes: > 0 } m ? (double)m.UsedBytes / m.TotalBytes : null;
        double? vramRatio = firstGpu is { MemoryUsedMb: not null, MemoryTotalMb: > 0 }
            ? (double)firstGpu.MemoryUsedMb.Value / firstGpu.MemoryTotalMb.Value
            : null;

        telemetryGrid.Children.Add(BuildRingColumn(cpuRatio, gpuRatio, gpuRatio.HasValue ? "CPU/GPU" : "负载"));
        telemetryGrid.Children.Add(BuildRingColumn(ramRatio, vramRatio, vramRatio.HasValue ? "内存/显存" : "内存"));
        telemetryGrid.Children.Add(BuildDiskStackedColumn(snap));
        telemetryGrid.Children.Add(BuildContainerOrGpuStackedColumn(snap));

        root.Children.Add(telemetryGrid);

        // Live Network Bandwidth Footer Strip (matches macOS StatusHostCard)
        if (connected && snap?.Network is not null)
        {
            var net = snap.Network;
            root.Children.Add(new Border
            {
                Height = 1,
                Background = (Brush)FindResource("BorderSubtleBrush"),
                Margin = new Thickness(0, 14, 0, 10)
            });

            var netDock = new DockPanel();
            var totalText = new System.Windows.Controls.TextBlock
            {
                Text = $"累计 ↓{DisplayFormatters.FormatBytes(net.RxBytesTotal)} · ↑{DisplayFormatters.FormatBytes(net.TxBytesTotal)}",
                FontSize = 11,
                FontFamily = (FontFamily)FindResource("MonoFont"),
                Foreground = (Brush)FindResource("TextMutedBrush"),
                VerticalAlignment = VerticalAlignment.Center
            };
            DockPanel.SetDock(totalText, Dock.Right);
            netDock.Children.Add(totalText);

            var speeds = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            speeds.Children.Add(CrispIcon.Create("ArrowDown", 11, (Brush)FindResource("SuccessBrush"), stroke: 2.1));
            speeds.Children.Add(new System.Windows.Controls.TextBlock
            {
                Text = DisplayFormatters.FormatNetworkSpeed(net.RxBytesPerSec),
                FontSize = 11.5,
                FontWeight = FontWeights.Medium,
                FontFamily = (FontFamily)FindResource("MonoFont"),
                Foreground = (Brush)FindResource("TextPrimaryBrush"),
                Margin = new Thickness(4, 0, 12, 0),
                VerticalAlignment = VerticalAlignment.Center
            });
            speeds.Children.Add(CrispIcon.Create("ArrowUp", 11, (Brush)FindResource("GpuAccentBrush"), stroke: 2.1));
            speeds.Children.Add(new System.Windows.Controls.TextBlock
            {
                Text = DisplayFormatters.FormatNetworkSpeed(net.TxBytesPerSec),
                FontSize = 11.5,
                FontWeight = FontWeights.Medium,
                FontFamily = (FontFamily)FindResource("MonoFont"),
                Foreground = (Brush)FindResource("TextPrimaryBrush"),
                Margin = new Thickness(4, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center
            });
            netDock.Children.Add(speeds);
            root.Children.Add(netDock);
        }

        card.Child = root;
        card.MouseLeftButtonDown += (_, _) => HostSelected?.Invoke(host.Id);
        return card;
    }

    private StackPanel BuildRingColumn(double? primary, double? secondary, string caption)
    {
        var sp = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        sp.Children.Add(new MetricRingControl
        {
            PrimaryProgress = primary,
            SecondaryProgress = secondary,
            RingSize = 52,
            HorizontalAlignment = HorizontalAlignment.Center
        });
        sp.Children.Add(new System.Windows.Controls.TextBlock
        {
            Text = caption,
            FontSize = 12,
            Foreground = (Brush)FindResource("TextSecondaryBrush"),
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 6, 0, 0)
        });
        return sp;
    }

    private StackPanel BuildDiskStackedColumn(HostSnapshot? snap)
    {
        var disks = (snap?.Disks ?? []).Where(d => !d.Mount.StartsWith("/boot/efi", StringComparison.OrdinalIgnoreCase)).ToList();
        ulong total = disks.Aggregate(0UL, (acc, d) => acc + d.TotalBytes);
        ulong used = disks.Aggregate(0UL, (acc, d) => acc + d.UsedBytes);
        ulong free = total > used ? total - used : 0UL;
        bool highDisk = disks.Any(d => d.Percent >= 90);
        var (uVal, uUnit) = total > 0 ? SplitBytes(used) : ("-", "");
        var (fVal, fUnit) = total > 0 ? SplitBytes(free) : ("-", "");
        string usedLbl = disks.Count > 1 ? $"总盘({disks.Count})" : "已用盘";

        return BuildStackedMetric(uVal, uUnit, usedLbl, fVal, fUnit, "可用盘",
            topAlert: highDisk, bottomBrush: null);
    }

    private StackPanel BuildContainerOrGpuStackedColumn(HostSnapshot? snap)
    {
        int total = snap?.Containers.Count ?? 0;
        int running = snap?.Containers.Count(c => c.State.Equals("running", StringComparison.OrdinalIgnoreCase)) ?? 0;
        int? rtt = snap?.ActiveEndpoint?.RttMs;
        string rttVal = rtt is not null ? rtt.Value.ToString() : "-";
        string rttUnit = rtt is not null ? "ms" : "";
        Brush? rttBrush = rtt is not null ? LatencyBrush(rtt.Value) : null;

        var gpu = snap?.Gpus.FirstOrDefault();
        if (gpu?.TemperatureC is not null && total == 0)
        {
            return BuildStackedMetric($"{gpu.TemperatureC:F0}", "°C", "GPU 温度", rttVal, rttUnit, "延迟",
                topAlert: gpu.TemperatureC >= 80, bottomBrush: rttBrush);
        }

        return BuildStackedMetric(total > 0 ? $"{running}/{total}" : "-", "", "容器", rttVal, rttUnit, "延迟",
            topAlert: total > 0 && running < total, bottomBrush: rttBrush);
    }

    private StackPanel BuildStackedMetric(
        string topVal, string topUnit, string topLbl,
        string botVal, string botUnit, string botLbl,
        bool topAlert, Brush? bottomBrush)
    {
        var sp = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        sp.Children.Add(BuildMetricLine(topVal, topUnit, topLbl, topAlert ? (Brush)FindResource("WarningBrush") : (Brush)FindResource("TextPrimaryBrush")));
        var bot = BuildMetricLine(botVal, botUnit, botLbl, bottomBrush ?? (Brush)FindResource("TextPrimaryBrush"));
        bot.Margin = new Thickness(0, 7, 0, 0);
        sp.Children.Add(bot);
        return sp;
    }

    private StackPanel BuildMetricLine(string val, string unit, string label, Brush valBrush)
    {
        var block = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
        row.Children.Add(new System.Windows.Controls.TextBlock
        {
            Text = val,
            FontSize = 14.5,
            FontWeight = FontWeights.SemiBold,
            FontFamily = (FontFamily)FindResource("MonoFont"),
            Foreground = valBrush
        });
        if (!string.IsNullOrEmpty(unit))
        {
            row.Children.Add(new System.Windows.Controls.TextBlock
            {
                Text = unit,
                FontSize = 10.5,
                Foreground = (Brush)FindResource("TextSecondaryBrush"),
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(1.5, 0, 0, 1.5)
            });
        }
        block.Children.Add(row);
        block.Children.Add(new System.Windows.Controls.TextBlock
        {
            Text = label,
            FontSize = 11.5,
            Foreground = (Brush)FindResource("TextMutedBrush"),
            HorizontalAlignment = HorizontalAlignment.Center
        });
        return block;
    }

    private Border BuildCompactRow(HostItem host, HostSnapshot? snap)
    {
        bool connected = snap is { Reachable: true } && string.IsNullOrWhiteSpace(snap.Error);
        var row = new Border
        {
            Padding = new Thickness(18, 12, 18, 12),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(1),
            BorderBrush = Brushes.Transparent,
            Cursor = Cursors.Hand,
            AllowDrop = true
        };
        if (_menuCallbacks is not null)
            row.ContextMenu = HostContextMenuFactory.Build(this, host, _menuCallbacks);
        row.MouseEnter += (_, _) => row.Background = (Brush)FindResource("NavHoverBrush");
        row.MouseLeave += (_, _) => row.Background = Brushes.Transparent;
        AttachHostFileDrop(row, host, null, null);

        var dock = new DockPanel();

        var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var btnFiles = new System.Windows.Controls.Button
        {
            Content = "文件",
            Style = (Style)FindResource("SecondaryButton"),
            Padding = new Thickness(10, 4, 10, 4),
            FontSize = 11.5,
            Margin = new Thickness(0, 0, 6, 0)
        };
        btnFiles.Click += (_, ev) => { ev.Handled = true; FilesRequested?.Invoke(host); };
        actions.Children.Add(btnFiles);

        var btnTerm = BuildSquareIconButton("Terminal", $"连接 {host.Name}");
        btnTerm.Click += (_, ev) => { ev.Handled = true; TerminalRequested?.Invoke(host); };
        actions.Children.Add(btnTerm);

        DockPanel.SetDock(actions, Dock.Right);
        dock.Children.Add(actions);

        var metrics = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 16, 0) };
        if (connected && snap is not null)
        {
            if (snap.CpuPercent is not null)
                metrics.Children.Add(InlineMonoMetric($"CPU {snap.CpuPercent:F0}%", UsageBrush(snap.CpuPercent.Value / 100.0)));
            if (snap.Memory is not null)
                metrics.Children.Add(InlineMonoMetric($"RAM {snap.Memory.Percent:F0}%", UsageBrush(snap.Memory.Percent / 100.0)));
            if (snap.Network is not null && (snap.Network.RxBytesPerSec is not null || snap.Network.TxBytesPerSec is not null))
                metrics.Children.Add(InlineMonoMetric($"↓{DisplayFormatters.FormatNetworkSpeed(snap.Network.RxBytesPerSec)} ↑{DisplayFormatters.FormatNetworkSpeed(snap.Network.TxBytesPerSec)}", (Brush)FindResource("TextSecondaryBrush")));
            if (snap.ActiveEndpoint is not null)
                metrics.Children.Add(InlineMonoMetric($"{snap.ActiveEndpoint.Label} · {snap.ActiveEndpoint.RttMs}ms", LatencyBrush(snap.ActiveEndpoint.RttMs)));
        }
        else if (snap is not null)
        {
            metrics.Children.Add(InlineMonoMetric("离线", (Brush)FindResource("WarningBrush")));
        }
        DockPanel.SetDock(metrics, Dock.Right);
        dock.Children.Add(metrics);

        var left = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        left.Children.Add(new Ellipse
        {
            Width = 7, Height = 7, Margin = new Thickness(0, 0, 12, 0),
            Fill = snap is null ? (Brush)FindResource("TextMutedBrush") : connected ? (Brush)FindResource("SuccessBrush") : (Brush)FindResource("WarningBrush")
        });

        var info = new StackPanel();
        var nameRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        nameRow.Children.Add(OsBadgeFactory.Create(snap?.System?.OsName ?? host.Profile.OsHint, 16));
        nameRow.Children.Add(new System.Windows.Controls.TextBlock
        {
            Text = host.Name, FontSize = 13.5, FontWeight = FontWeights.SemiBold,
            Foreground = (Brush)FindResource("TextPrimaryBrush"), Margin = new Thickness(7, 0, 8, 0)
        });
        nameRow.Children.Add(new Border
        {
            CornerRadius = new CornerRadius(9), Padding = new Thickness(7, 1, 7, 1),
            Background = (Brush)FindResource("SurfaceAltBgBrush"),
            Child = new System.Windows.Controls.TextBlock { Text = DisplayFormatters.HostDisplayGroup(host), FontSize = 10.5, Foreground = (Brush)FindResource("TextSecondaryBrush") }
        });
        info.Children.Add(nameRow);
        info.Children.Add(new System.Windows.Controls.TextBlock
        {
            Text = $"{host.Username}@{DisplayFormatters.PrimaryEndpointLabel(host)}{(host.Endpoints.Count > 1 ? $" · +{host.Endpoints.Count - 1} 备用入口" : "")}",
            FontSize = 12, FontFamily = (FontFamily)FindResource("MonoFont"),
            Foreground = (Brush)FindResource("TextMutedBrush"), Margin = new Thickness(0, 2, 0, 0)
        });
        left.Children.Add(info);
        dock.Children.Add(left);

        row.Child = dock;
        row.MouseLeftButtonDown += (_, _) => HostSelected?.Invoke(host.Id);
        return row;
    }

    private System.Windows.Controls.Button BuildSquareIconButton(string iconKind, string tooltip) => new()
    {
        Style = (Style)FindResource("SecondaryButton"),
        Width = 28,
        Height = 28,
        Padding = new Thickness(0),
        ToolTip = tooltip,
        Content = CrispIcon.Create(iconKind, 13.5, (Brush)FindResource("TextPrimaryBrush"))
    };

    private System.Windows.Controls.TextBlock InlineMonoMetric(string text, Brush brush) => new()
    {
        Text = text,
        FontSize = 11.5,
        FontFamily = (FontFamily)FindResource("MonoFont"),
        Foreground = brush,
        Margin = new Thickness(12, 0, 0, 0)
    };

    private Brush LatencyBrush(int rttMs)
        => (Brush)FindResource(rttMs >= 300 ? "DangerBrush" : rttMs >= 100 ? "WarningBrush" : "SuccessBrush");

    private Brush UsageBrush(double ratio)
        => (Brush)FindResource(ratio >= 0.88 ? "DangerBrush" : ratio >= 0.70 ? "WarningBrush" : "SuccessBrush");

    private static (string Val, string Unit) SplitBytes(ulong bytes)
    {
        const double tib = 1024d * 1024 * 1024 * 1024;
        const double gib = 1024d * 1024 * 1024;
        const double mib = 1024d * 1024;
        if (bytes >= tib) return ($"{bytes / tib:F1}", "T");
        if (bytes >= gib) return ($"{bytes / gib:F0}", "G");
        return ($"{bytes / mib:F0}", "M");
    }

    private void AttachHostFileDrop(Border target, HostItem host, string? normalBgKey, string? normalBorderKey)
    {
        target.DragEnter += (_, e) =>
        {
            if (e.Data.GetDataPresent(DataFormats.FileDrop))
            {
                e.Effects = DragDropEffects.Copy;
                target.Background = (Brush)FindResource("AccentSoftBrush");
                target.BorderBrush = (Brush)FindResource("AccentBrush");
                e.Handled = true;
            }
            else
            {
                e.Effects = DragDropEffects.None;
            }
        };
        target.DragOver += (_, e) =>
        {
            e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
        };
        target.DragLeave += (_, _) =>
        {
            target.Background = normalBgKey is not null ? (Brush)FindResource(normalBgKey) : Brushes.Transparent;
            target.BorderBrush = normalBorderKey is not null ? (Brush)FindResource(normalBorderKey) : Brushes.Transparent;
        };
        target.Drop += (_, e) =>
        {
            target.Background = normalBgKey is not null ? (Brush)FindResource(normalBgKey) : Brushes.Transparent;
            target.BorderBrush = normalBorderKey is not null ? (Brush)FindResource(normalBorderKey) : Brushes.Transparent;
            if (e.Data.GetDataPresent(DataFormats.FileDrop) && e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
            {
                e.Handled = true;
                FilesDroppedOnHost?.Invoke(host, files);
            }
        };
    }

    private void OnAddHostClick(object sender, RoutedEventArgs e) => AddHostRequested?.Invoke();
    private void OnImportSshClick(object sender, RoutedEventArgs e) => ImportSshRequested?.Invoke();
    private void OnManageVaultClick(object sender, RoutedEventArgs e) => ManageVaultRequested?.Invoke();
}
