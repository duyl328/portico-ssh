using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Shapes;
using WpfUi = Wpf.Ui.Controls;

namespace Portico.Windows.Dialogs;

public sealed record EndpointProbeResult(
    string Label,
    string Address,
    int Port,
    bool Reachable,
    long RttMs,
    string Banner,
    string? Error);

public sealed record EndpointDraft(
    string? Id,
    string Label,
    string Address,
    int Port,
    int Priority,
    bool Locked);

public sealed record EndpointProbeBatchSummary(
    int ReachableCount,
    int TotalCount,
    EndpointProbeResult? FastestReachable,
    bool CanOptimizeOrder,
    string SummaryText);

/// <summary>
/// Manages multi-network endpoint rows for <see cref="HostFormContent"/>: ordering, locking,
/// pasted SSH quick-parse hook, concurrent TCP/SSH banner probing, inline quiet RTT badges,
/// and latency-based optimal endpoint sorting.
/// </summary>
internal sealed class HostEndpointListEditor
{
    private sealed class EndpointRow
    {
        public string? Id { get; init; }
        public required WpfUi.TextBox LabelBox { get; init; }
        public required WpfUi.TextBox AddressBox { get; init; }
        public required WpfUi.TextBox PortBox { get; init; }
        public required Border ProbeBadge { get; init; }
        public required Ellipse ProbeDot { get; init; }
        public required TextBlock ProbeBadgeText { get; init; }
        public required WpfUi.Button LockButton { get; init; }
        public required Grid Container { get; init; }
        public bool Locked { get; set; }
        public EndpointProbeResult? LastProbe { get; set; }
    }

    private readonly StackPanel _panel;
    private readonly Action<ParsedSshSpec> _onQuickSshParsed;
    private readonly List<EndpointRow> _rows = new();
    private bool _parsingQuickSsh;

    public int Count => _rows.Count;

    public HostEndpointListEditor(StackPanel panel, Action<ParsedSshSpec> onQuickSshParsed)
    {
        _panel = panel;
        _onQuickSshParsed = onQuickSshParsed;
    }

    public void AddRow(string? id, string label, string address, int port, bool locked)
    {
        var grid = new Grid { Margin = new Thickness(0, 0, 0, 6) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(82) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(6) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(6) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(60) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(6) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var lblBox = new WpfUi.TextBox
        {
            Text = label,
            PlaceholderText = "标签",
            Padding = new Thickness(8, 5, 8, 5),
            FontSize = 12,
            ToolTip = "标签（如 LAN / Tailscale / 公网）"
        };
        var addrBox = new WpfUi.TextBox
        {
            Text = address,
            PlaceholderText = "IP、域名或粘贴 ssh user@host -p 2222",
            Padding = new Thickness(8, 5, 8, 5),
            FontSize = 12,
            ToolTip = "IP、域名或粘贴 ssh user@host -p 2222 自动解析"
        };
        Typography.SetNumeralAlignment(addrBox, FontNumeralAlignment.Tabular);

        var portBox = new WpfUi.TextBox
        {
            Text = port.ToString(),
            PlaceholderText = "22",
            Padding = new Thickness(8, 5, 8, 5),
            FontSize = 12,
            ToolTip = "SSH 端口"
        };
        Typography.SetNumeralAlignment(portBox, FontNumeralAlignment.Tabular);

        var probeDot = new Ellipse
        {
            Width = 6,
            Height = 6,
            Margin = new Thickness(0, 0, 4, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed
        };
        probeDot.SetResourceReference(Shape.FillProperty, "StatusOnlineBrush");

        var probeText = new TextBlock
        {
            Text = string.Empty,
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        Typography.SetNumeralAlignment(probeText, FontNumeralAlignment.Tabular);
        probeText.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");

        var probeRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        probeRow.Children.Add(probeDot);
        probeRow.Children.Add(probeText);

        var probeBadge = new Border
        {
            CornerRadius = new CornerRadius(4),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(6, 2, 6, 2),
            Margin = new Thickness(0, 0, 4, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed,
            Child = probeRow
        };
        probeBadge.SetResourceReference(Border.BackgroundProperty, "QuietLatencyBgBrush");
        probeBadge.SetResourceReference(Border.BorderBrushProperty, "QuietTierBorderBrush");

        var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var btnUp = BuildSubtleIconButton(WpfUi.SymbolRegular.ArrowUp16, "提高优先级");
        var btnDown = BuildSubtleIconButton(WpfUi.SymbolRegular.ArrowDown16, "降低优先级");

        var btnLock = new WpfUi.Button
        {
            Content = locked ? "已锁" : "自动",
            Appearance = locked ? WpfUi.ControlAppearance.Primary : WpfUi.ControlAppearance.Transparent,
            BorderThickness = locked ? new Thickness(1) : new Thickness(0),
            Padding = new Thickness(8, 4, 8, 4),
            FontSize = 12,
            Height = 30,
            Margin = new Thickness(0, 0, 2, 0),
            ToolTip = "锁定优先走此入口"
        };
        if (!locked)
            btnLock.SetResourceReference(Control.ForegroundProperty, "TextFillColorSecondaryBrush");

        var btnDel = BuildSubtleIconButton(WpfUi.SymbolRegular.Dismiss16, "移除入口");

        actions.Children.Add(probeBadge);
        actions.Children.Add(btnUp);
        actions.Children.Add(btnDown);
        actions.Children.Add(btnLock);
        actions.Children.Add(btnDel);

        var row = new EndpointRow
        {
            Id = id,
            LabelBox = lblBox,
            AddressBox = addrBox,
            PortBox = portBox,
            ProbeBadge = probeBadge,
            ProbeDot = probeDot,
            ProbeBadgeText = probeText,
            LockButton = btnLock,
            Container = grid,
            Locked = locked
        };

        addrBox.TextChanged += (_, _) => HandleQuickSshPaste(row);

        Grid.SetColumn(lblBox, 0);
        Grid.SetColumn(addrBox, 2);
        Grid.SetColumn(portBox, 4);
        Grid.SetColumn(actions, 6);
        grid.Children.Add(lblBox);
        grid.Children.Add(addrBox);
        grid.Children.Add(portBox);
        grid.Children.Add(actions);

        btnUp.Click += (_, _) => MoveRow(row, -1);
        btnDown.Click += (_, _) => MoveRow(row, +1);
        btnLock.Click += (_, _) => ToggleLock(row);
        btnDel.Click += (_, _) =>
        {
            if (_rows.Count <= 1) return;
            _rows.Remove(row);
            _panel.Children.Remove(grid);
        };

        _rows.Add(row);
        _panel.Children.Add(grid);
    }

    public void AddDefaultNextRow()
    {
        string defaultLabel = _rows.Count == 1 ? "Tailscale" : "Public";
        AddRow(null, defaultLabel, string.Empty, 22, false);
    }

    public void SetFirstRowAddressForTesting(string rawAddress)
    {
        if (_rows.Count > 0)
            _rows[0].AddressBox.Text = rawAddress;
    }

    public IReadOnlyList<EndpointDraft> SnapshotDrafts()
    {
        var list = new List<EndpointDraft>(_rows.Count);
        for (int i = 0; i < _rows.Count; i++)
        {
            var r = _rows[i];
            int port = int.TryParse(r.PortBox.Text.Trim(), out int p) ? p : 22;
            string lbl = string.IsNullOrWhiteSpace(r.LabelBox.Text) ? $"EP-{i + 1}" : r.LabelBox.Text.Trim();
            list.Add(new EndpointDraft(r.Id, lbl, r.AddressBox.Text.Trim(), port, i, r.Locked));
        }
        return list;
    }

    public bool TryCollectRpcEndpoints(out List<Dictionary<string, object?>> endpoints, out string? validationError)
    {
        endpoints = new List<Dictionary<string, object?>>();
        validationError = null;

        for (int i = 0; i < _rows.Count; i++)
        {
            var r = _rows[i];
            string addr = r.AddressBox.Text.Trim();
            if (string.IsNullOrEmpty(addr)) continue;
            if (!int.TryParse(r.PortBox.Text.Trim(), out int port) || port < 1 || port > 65535)
            {
                validationError = $"入口 #{i + 1}：端口必须在 1–65535 之间。";
                return false;
            }
            var ep = new Dictionary<string, object?>
            {
                ["label"] = string.IsNullOrWhiteSpace(r.LabelBox.Text) ? $"EP-{i + 1}" : r.LabelBox.Text.Trim(),
                ["address"] = addr,
                ["port"] = port,
                ["priority"] = i,
                ["locked"] = r.Locked
            };
            if (!string.IsNullOrWhiteSpace(r.Id))
                ep["id"] = r.Id;
            endpoints.Add(ep);
        }

        if (endpoints.Count == 0)
        {
            validationError = "至少需要填写一个有效的网络入口地址。";
            return false;
        }
        return true;
    }

    public async Task<EndpointProbeBatchSummary?> ProbeAllAsync(
        Func<string, string, int, Task<EndpointProbeResult>>? prober = null)
    {
        var targets = new List<(EndpointRow Row, string Label, string Address, int Port)>();
        for (int i = 0; i < _rows.Count; i++)
        {
            var row = _rows[i];
            string addr = row.AddressBox.Text.Trim();
            if (string.IsNullOrWhiteSpace(addr))
            {
                row.LastProbe = null;
                row.ProbeBadge.Visibility = Visibility.Collapsed;
                continue;
            }
            string lbl = string.IsNullOrWhiteSpace(row.LabelBox.Text) ? $"EP-{i + 1}" : row.LabelBox.Text.Trim();
            int port = int.TryParse(row.PortBox.Text.Trim(), out int p) ? p : 22;
            targets.Add((row, lbl, addr, port));
        }

        if (targets.Count == 0)
            return null;

        var probeFn = prober ?? ProbeTcpBannerAsync;
        var results = await Task.WhenAll(targets.Select(t => probeFn(t.Label, t.Address, t.Port)));

        EndpointProbeResult? fastest = results
            .Where(r => r.Reachable)
            .OrderBy(r => r.RttMs)
            .FirstOrDefault();

        for (int i = 0; i < targets.Count; i++)
        {
            var row = targets[i].Row;
            var res = results[i];
            row.LastProbe = res;
            bool isFastest = fastest is not null && ReferenceEquals(res, fastest);
            ApplyProbeBadge(row, res, isFastest);
        }

        int reachable = results.Count(r => r.Reachable);
        bool canOptimize = ComputeOptimalOrder().Where((r, idx) => !ReferenceEquals(r, _rows[idx])).Any();

        var sb = new StringBuilder();
        sb.Append($"探测完成：{reachable}/{results.Length} 可达");
        if (fastest is not null)
            sb.Append($" · 最快推荐：{fastest.Label} ({fastest.Address}:{fastest.Port} · {fastest.RttMs} ms)");

        foreach (var r in results)
        {
            sb.AppendLine();
            sb.Append(r.Reachable
                ? $"  [OK] {r.Label} ({r.Address}:{r.Port}) · {r.RttMs} ms{(string.IsNullOrEmpty(r.Banner) ? string.Empty : $" · {r.Banner}")}"
                : $"  [失败] {r.Label} ({r.Address}:{r.Port}) · {r.Error}");
        }

        return new EndpointProbeBatchSummary(reachable, results.Length, fastest, canOptimize, sb.ToString());
    }

    public bool ApplyOptimalEndpointOrder()
    {
        var sorted = ComputeOptimalOrder();
        bool changed = sorted.Where((r, idx) => !ReferenceEquals(r, _rows[idx])).Any();
        if (!changed)
            return false;

        _rows.Clear();
        _rows.AddRange(sorted);
        RebuildVisualOrder();
        return true;
    }

    private List<EndpointRow> ComputeOptimalOrder()
    {
        return _rows
            .Select((row, index) => (row, index))
            .OrderByDescending(x => x.row.Locked)
            .ThenBy(x => x.row.LastProbe switch
            {
                { Reachable: true } => 0,
                null => 1,
                _ => 2
            })
            .ThenBy(x => x.row.LastProbe is { Reachable: true } p ? p.RttMs : long.MaxValue)
            .ThenBy(x => x.index)
            .Select(x => x.row)
            .ToList();
    }

    private static void ApplyProbeBadge(EndpointRow row, EndpointProbeResult res, bool isFastest)
    {
        row.ProbeBadge.Visibility = Visibility.Visible;
        if (!res.Reachable)
        {
            row.ProbeDot.Visibility = Visibility.Collapsed;
            row.ProbeBadgeText.Text = "不可达";
            row.ProbeBadgeText.SetResourceReference(TextBlock.ForegroundProperty, "StatusDangerBrush");
            row.ProbeBadge.SetResourceReference(Border.BackgroundProperty, "StatusDangerBgBrush");
            row.ProbeBadge.SetResourceReference(Border.BorderBrushProperty, "StatusDangerBorderBrush");
            row.ProbeBadge.ToolTip = res.Error;
            return;
        }

        string label = isFastest ? $"最快 {res.RttMs} ms" : $"{res.RttMs} ms";
        row.ProbeBadgeText.Text = label;
        row.ProbeBadge.ToolTip = string.IsNullOrWhiteSpace(res.Banner)
            ? $"TCP 可达 · {res.RttMs} ms"
            : $"{res.Banner} · {res.RttMs} ms";

        if (res.RttMs >= 300)
        {
            row.ProbeDot.Visibility = Visibility.Collapsed;
            row.ProbeBadgeText.SetResourceReference(TextBlock.ForegroundProperty, "StatusDangerBrush");
            row.ProbeBadge.SetResourceReference(Border.BackgroundProperty, "StatusDangerBgBrush");
            row.ProbeBadge.SetResourceReference(Border.BorderBrushProperty, "StatusDangerBorderBrush");
        }
        else if (res.RttMs >= 80)
        {
            row.ProbeDot.Visibility = Visibility.Collapsed;
            row.ProbeBadgeText.SetResourceReference(TextBlock.ForegroundProperty, "StatusWarnBrush");
            row.ProbeBadge.SetResourceReference(Border.BackgroundProperty, "StatusWarnBgBrush");
            row.ProbeBadge.SetResourceReference(Border.BorderBrushProperty, "StatusWarnBorderBrush");
        }
        else
        {
            // Phase 2 Healthy State is Quiet: neutral pill + single 6px green dot
            row.ProbeDot.Visibility = Visibility.Visible;
            row.ProbeBadgeText.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
            row.ProbeBadge.SetResourceReference(Border.BackgroundProperty, "QuietLatencyBgBrush");
            row.ProbeBadge.SetResourceReference(Border.BorderBrushProperty, "QuietTierBorderBrush");
        }
    }

    private static async Task<EndpointProbeResult> ProbeTcpBannerAsync(string label, string host, int port)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            using var tcp = new TcpClient();
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(2200));
            await tcp.ConnectAsync(host, port, cts.Token);
            long ms = sw.ElapsedMilliseconds;
            string banner = string.Empty;
            try
            {
                using var stream = tcp.GetStream();
                var buf = new byte[128];
                using var readCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(900));
                int n = await stream.ReadAsync(buf, readCts.Token);
                if (n > 0)
                {
                    banner = Encoding.ASCII.GetString(buf, 0, n)
                        .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
                        .FirstOrDefault() ?? string.Empty;
                }
            }
            catch { }
            return new EndpointProbeResult(label, host, port, true, ms, banner, null);
        }
        catch (Exception ex)
        {
            return new EndpointProbeResult(label, host, port, false, -1, string.Empty, ex.Message);
        }
    }

    private void HandleQuickSshPaste(EndpointRow row)
    {
        if (_parsingQuickSsh) return;
        if (!HostSshQuickParser.TryParse(row.AddressBox.Text, out var parsed) || parsed is null)
            return;

        _parsingQuickSsh = true;
        try
        {
            row.AddressBox.Text = parsed.Host;
            if (parsed.Port is int p)
                row.PortBox.Text = p.ToString();
            _onQuickSshParsed(parsed);
        }
        finally
        {
            _parsingQuickSsh = false;
        }
    }

    private void ToggleLock(EndpointRow row)
    {
        bool next = !row.Locked;
        foreach (var r in _rows)
        {
            r.Locked = false;
            r.LockButton.Content = "自动";
            r.LockButton.Appearance = WpfUi.ControlAppearance.Transparent;
            r.LockButton.BorderThickness = new Thickness(0);
            r.LockButton.SetResourceReference(Control.ForegroundProperty, "TextFillColorSecondaryBrush");
        }
        row.Locked = next;
        row.LockButton.Content = next ? "已锁" : "自动";
        row.LockButton.Appearance = next ? WpfUi.ControlAppearance.Primary : WpfUi.ControlAppearance.Transparent;
        row.LockButton.BorderThickness = next ? new Thickness(1) : new Thickness(0);
        if (next)
            row.LockButton.ClearValue(Control.ForegroundProperty);
        else
            row.LockButton.SetResourceReference(Control.ForegroundProperty, "TextFillColorSecondaryBrush");
    }

    private void MoveRow(EndpointRow row, int delta)
    {
        int idx = _rows.IndexOf(row);
        int next = idx + delta;
        if (idx < 0 || next < 0 || next >= _rows.Count) return;
        _rows.RemoveAt(idx);
        _rows.Insert(next, row);
        RebuildVisualOrder();
    }

    private void RebuildVisualOrder()
    {
        _panel.Children.Clear();
        foreach (var r in _rows)
            _panel.Children.Add(r.Container);
    }

    private static WpfUi.Button BuildSubtleIconButton(WpfUi.SymbolRegular symbol, string tooltip)
    {
        var btn = new WpfUi.Button
        {
            Icon = new WpfUi.SymbolIcon(symbol),
            Appearance = WpfUi.ControlAppearance.Transparent,
            BorderThickness = new Thickness(0),
            Width = 28,
            Height = 30,
            Padding = new Thickness(0),
            Margin = new Thickness(0, 0, 2, 0),
            ToolTip = tooltip
        };
        btn.SetResourceReference(Control.ForegroundProperty, "TextFillColorSecondaryBrush");
        return btn;
    }
}
