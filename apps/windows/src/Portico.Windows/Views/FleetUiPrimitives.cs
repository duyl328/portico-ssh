using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using Portico.Windows.Models;
using Wpf.Ui.Controls;

namespace Portico.Windows.Views;

internal sealed record FleetItemCallbacks(
    Func<object, object> FindResource,
    Func<HostItem, ContextMenu?> BuildContextMenu,
    Action<string> OnSelectHost,
    Action<HostItem> OnFiles,
    Action<HostItem> OnTerminal,
    Action<HostItem> OnAuth,
    Action<HostItem, string[]> OnFilesDropped,
    Action<string> OnHostContainers);

internal sealed record FleetDiskSummary(
    int DiskCount,
    ulong TotalBytes,
    ulong UsedBytes,
    ulong FreeBytes,
    double? UsedPercent,
    bool HighUsage,
    string UsedText,
    string FreeText,
    string Tooltip);

/// <summary>
/// Shared Fluent 2 primitives, telemetry formatters, hover-reveal helpers, and drag-and-drop
/// wiring used by both <see cref="FleetCardBuilder"/> and <see cref="FleetListBuilder"/>.
/// Strictly adheres to the 5-level Type Ramp (12/14/16/20) and 3-tier Fluent ink hierarchy.
/// </summary>
internal static class FleetUiPrimitives
{
    public const double StatusDotSize = 6.0;

    public static System.Windows.Controls.TextBlock CreateBodyStrongText(string text, bool mono = false, bool tabular = false)
    {
        var tb = new System.Windows.Controls.TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center };
        string styleKey = mono
            ? "FluentMonoBodyStrongStyle"
            : tabular
                ? "FluentTabularBodyStrongStyle"
                : "FluentBodyStrongStyle";
        tb.SetResourceReference(FrameworkElement.StyleProperty, styleKey);
        return tb;
    }

    public static System.Windows.Controls.TextBlock CreateCaptionText(string text, bool mono = false, bool muted = false, bool tabular = false)
    {
        var tb = new System.Windows.Controls.TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center };
        string styleKey = (mono, tabular, muted) switch
        {
            (true, _, true) => "FluentMonoCaptionMutedStyle",
            (true, _, false) => "FluentMonoCaptionStyle",
            (false, true, true) => "FluentTabularCaptionMutedStyle",
            (false, true, false) => "FluentTabularCaptionStyle",
            (false, false, true) => "FluentCaptionMutedStyle",
            _ => "FluentCaptionStyle"
        };
        tb.SetResourceReference(FrameworkElement.StyleProperty, styleKey);
        return tb;
    }

    public static Ellipse CreateStatusDot(string brushKey, Thickness margin)
    {
        var dot = new Ellipse { Width = StatusDotSize, Height = StatusDotSize, VerticalAlignment = VerticalAlignment.Center, Margin = margin, SnapsToDevicePixels = true };
        dot.SetResourceReference(Shape.FillProperty, brushKey);
        return dot;
    }

    public static ProgressBar CreateMetricBar(double? percent, string defaultFillBrushKey = "AccentFillColorDefaultBrush", double height = 4.0)
    {
        var bar = new ProgressBar { Minimum = 0, Maximum = 100, Value = percent.HasValue ? Math.Clamp(percent.Value, 0, 100) : 0, Height = height, Margin = new Thickness(0, 6, 0, 0) };
        bar.SetResourceReference(FrameworkElement.StyleProperty, "ModernProgressBar");
        bar.SetResourceReference(Control.ForegroundProperty, ResolveMetricFillBrushKey(percent, defaultFillBrushKey));
        return bar;
    }

    public static string ResolveMetricFillBrushKey(double? percent, string defaultBrushKey = "AccentFillColorDefaultBrush")
    {
        if (!percent.HasValue) return "StatusMutedBrush";
        if (percent.Value >= 90.0) return "StatusDangerBrush";
        if (percent.Value >= 75.0) return "StatusWarnBrush";
        return "AccentFillColorDefaultBrush";
    }

    public static string ResolveUsageTextBrushKey(double? percent)
    {
        if (!percent.HasValue) return "TextFillColorTertiaryBrush";
        if (percent.Value >= 90.0) return "StatusDangerBrush";
        if (percent.Value >= 75.0) return "StatusWarnBrush";
        return "TextFillColorPrimaryBrush";
    }

    public static Border CreateSubtleTag(
        string text,
        string bgKey,
        string fgKey,
        bool mono = false,
        bool bold = false,
        string? dotBrushKey = null,
        string? tooltip = null,
        string? borderBrushKey = null,
        bool tabular = false)
    {
        var pill = new Border
        {
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(7, 2, 7, 2),
            Margin = new Thickness(6, 0, 0, 0),
            BorderThickness = string.IsNullOrEmpty(borderBrushKey) ? new Thickness(0) : new Thickness(1),
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = tooltip,
            UseLayoutRounding = true,
            SnapsToDevicePixels = true
        };
        pill.SetResourceReference(Border.BackgroundProperty, bgKey);
        if (!string.IsNullOrEmpty(borderBrushKey))
            pill.SetResourceReference(Border.BorderBrushProperty, borderBrushKey);

        var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        if (!string.IsNullOrEmpty(dotBrushKey))
        {
            var dot = new Ellipse
            {
                Width = 6,
                Height = 6,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 5, 0)
            };
            dot.SetResourceReference(Shape.FillProperty, dotBrushKey);
            row.Children.Add(dot);
        }

        var lbl = CreateCaptionText(text, mono: mono, muted: false, tabular: tabular);
        lbl.FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal;
        lbl.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, fgKey);
        row.Children.Add(lbl);

        pill.Child = row;
        return pill;
    }

    public static Border CreateTierTag(string rawTier)
    {
        string tier = HostTierHelper.Normalize(rawTier);
        // Healthy State is Quiet: environment tier tags (DEV / STG / PROD / HW / RO)
        // stay neutral gray with a subtle border so amber/crimson belong solely to alerts.
        return CreateSubtleTag(
            HostTierHelper.ShortBadge(tier),
            bgKey: "QuietTierBgBrush",
            fgKey: "TextFillColorSecondaryBrush",
            mono: false,
            bold: true,
            tooltip: $"{HostTierHelper.DisplayName(tier)} · {HostTierHelper.PresetSubtitle(tier)}",
            borderBrushKey: "QuietTierBorderBrush");
    }

    public static Border CreateLatencyPill(EndpointHit ep)
    {
        string routePrefix = ep.Label.Equals("default", StringComparison.OrdinalIgnoreCase) ? "" : $"{ep.Label} ";
        // Healthy State is Quiet: < 150ms uses neutral muted pill + single 6px soft green dot.
        // Only >= 150ms shifts to soft amber caution, >= 300ms to danger.
        (string bgKey, string fgKey, string dotKey) = ep.RttMs >= 300
            ? ("StatusDangerBgBrush", "StatusDangerBrush", "StatusDangerBrush")
            : ep.RttMs >= 150
                ? ("StatusWarnBgBrush", "StatusWarnBrush", "StatusWarnBrush")
                : ("QuietLatencyBgBrush", "TextFillColorSecondaryBrush", "StatusOnlineBrush");

        return CreateSubtleTag(
            $"{routePrefix}{ep.RttMs}ms", bgKey, fgKey, mono: false, bold: false, dotBrushKey: dotKey,
            tooltip: $"当前路由：{ep.Label} ({ep.Address}:{ep.Port}) · RTT {ep.RttMs}ms",
            tabular: true);
    }

    public static Border CreateExitedContainerPill(string hostId, int exitedCount, bool allStopped, Action<string> onHostContainers)
    {
        var pill = CreateSubtleTag(
            $"{exitedCount} 退出",
            allStopped ? "StatusDangerBgBrush" : "StatusWarnBgBrush",
            allStopped ? "StatusDangerBrush" : "StatusWarnBrush",
            mono: false, bold: true,
            tooltip: $"有 {exitedCount} 个容器异常退出 · 点击查看容器");
        pill.Cursor = Cursors.Hand;
        pill.MouseLeftButtonDown += (_, ev) => { ev.Handled = true; onHostContainers(hostId); };
        return pill;
    }

    public static Wpf.Ui.Controls.Button CreateSubtleIconButton(SymbolRegular symbol, string tooltip, bool enabled = true)
    {
        var btn = new Wpf.Ui.Controls.Button
        {
            Appearance = ControlAppearance.Transparent,
            BorderThickness = new Thickness(0),
            Width = 28,
            Height = 28,
            Padding = new Thickness(0),
            Icon = new SymbolIcon(symbol) { FontSize = 15 },
            ToolTip = tooltip,
            IsEnabled = enabled
        };
        btn.SetResourceReference(Control.ForegroundProperty, "TextFillColorSecondaryBrush");
        if (!enabled)
            btn.Opacity = 0.35;
        return btn;
    }

    public static Wpf.Ui.Controls.Button CreateOverflowMenuButton(FrameworkElement ownerWithContextMenu, HostItem host)
    {
        var btn = CreateSubtleIconButton(SymbolRegular.MoreHorizontal20, $"更多操作 ({host.Name})");
        btn.Click += (_, ev) =>
        {
            ev.Handled = true;
            if (ownerWithContextMenu.ContextMenu is not null)
            {
                ownerWithContextMenu.ContextMenu.PlacementTarget = btn;
                ownerWithContextMenu.ContextMenu.IsOpen = true;
            }
        };
        return btn;
    }

    public static void AttachHoverReveal(FrameworkElement container, params UIElement[] targets)
    {
        void SetState(bool visible)
        {
            foreach (var target in targets)
            {
                target.Opacity = visible ? 1.0 : 0.0;
                target.IsHitTestVisible = visible;
            }
        }

        SetState(false);
        void Update() => SetState(container.IsMouseOver || container.IsKeyboardFocusWithin);
        container.MouseEnter += (_, _) => Update();
        container.MouseLeave += (_, _) => Update();
        container.IsKeyboardFocusWithinChanged += (_, _) => Update();
    }

    public static Border CreateCardHeaderOverlay(FrameworkElement card, UIElement hoverTools)
    {
        var backdrop = new Border
        {
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(2, 0, 2, 0),
            BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Child = hoverTools,
            UseLayoutRounding = true,
            SnapsToDevicePixels = true
        };
        backdrop.SetResourceReference(Border.BackgroundProperty, "CardBackgroundFillColorSecondaryBrush");
        backdrop.SetResourceReference(Border.BorderBrushProperty, "CardStrokeColorDefaultBrush");
        Panel.SetZIndex(backdrop, 2);
        AttachHoverReveal(card, backdrop, hoverTools);
        return backdrop;
    }

    public static InfoBar CreateAlertInfoBar(
        HostItem host,
        HostSnapshot? snap,
        bool isFpConflict,
        bool needsAuth,
        bool failed,
        bool compact = false,
        double rightActionReserve = 0.0)
    {
        InfoBarSeverity severity;
        string title;
        string message;
        string? tooltip = snap?.AuthGuidance?.Summary ?? snap?.Error;

        if (isFpConflict)
        {
            var fp = FingerprintMismatchInfo.Parse(snap?.Error);
            severity = InfoBarSeverity.Warning;
            title = compact ? "指纹冲突" : "远端公钥已变更";
            message = fp is not null
                ? (compact ? $"公钥已变更（{ShortenFingerprint(fp.Actual)}）" : $"新指纹 {ShortenFingerprint(fp.Actual)}，核验并信任后恢复。")
                : "远端主机公钥指纹已变更，核验后恢复连接。";
            if (fp is not null)
                tooltip = $"期望指纹：{fp.Expected}\n实际指纹：{fp.Actual}";
        }
        else if (needsAuth)
        {
            severity = InfoBarSeverity.Warning;
            title = compact ? "待认证" : "凭证需要重新验证";
            string rawMsg = !string.IsNullOrWhiteSpace(snap?.AuthGuidance?.Summary)
                ? snap!.AuthGuidance!.Summary!
                : snap?.AuthGuidance is not null
                    ? DisplayFormatters.FormatAuthGuidanceSummary(snap.AuthGuidance)
                    : "需要完成 2FA 验证或部署 SSH 密钥以恢复连接。";
            message = compact ? TruncateSingleLine(rawMsg, 48) : TruncateSingleLine(rawMsg, 64);
        }
        else if (failed)
        {
            severity = InfoBarSeverity.Error;
            title = "连接失败";
            message = string.IsNullOrWhiteSpace(snap?.Error)
                ? "无法建立 SSH 连接，请检查网络路由或端口可达性。"
                : TruncateSingleLine(snap.Error, compact ? 48 : 72);
        }
        else
        {
            severity = InfoBarSeverity.Informational;
            title = "等待首次探测";
            string hint = string.Join(" · ",
                new[] { host.Profile.OsHint, host.Profile.Purpose }.Where(s => !string.IsNullOrWhiteSpace(s)));
            string rawHint = string.IsNullOrWhiteSpace(hint) ? "正在建立首次连接并采集主机遥测。" : hint;
            message = compact ? TruncateSingleLine(rawHint, 48) : rawHint;
        }

        double rightPad = rightActionReserve > 0 ? rightActionReserve : 10.0;
        var bar = new InfoBar
        {
            Title = title,
            Message = message,
            Severity = severity,
            FontSize = 12,
            Padding = compact ? new Thickness(10, 4, rightPad, 4) : new Thickness(10, 8, rightPad, 8),
            MinHeight = 0,
            IsOpen = true,
            IsClosable = false,
            ToolTip = tooltip
        };
        AutomationProperties.SetAutomationId(bar, $"FleetInfoBar_{host.Id}");
        return bar;
    }

    public static (string Label, Action Handler, string Prompt, string PromptBrushKey) ResolveAlertAction(
        HostItem host,
        bool isFpConflict,
        bool needsAuth,
        bool failed,
        FleetItemCallbacks cb)
    {
        if (isFpConflict)
            return ("核验指纹", () => cb.OnSelectHost(host.Id), "SSH 公钥指纹已变更 · 一键核验", "StatusWarnBrush");
        if (needsAuth)
            return ("重新验证", () => cb.OnAuth(host), "需要身份验证 (2FA / 密钥部署)", "StatusWarnBrush");
        if (failed)
            return ("查看诊断", () => cb.OnSelectHost(host.Id), "无法连接 · 查看网络与日志诊断", "StatusDangerBrush");
        return ("查看详情", () => cb.OnSelectHost(host.Id), "等待首次探测 · 点击查看详情", "TextFillColorTertiaryBrush");
    }

    public static string BuildHostSubtitle(HostItem host, HostSnapshot? snap, bool connected)
    {
        var primaryEp = host.Endpoints.OrderBy(e => e.Priority).FirstOrDefault();
        string epAddr = (connected ? snap?.ActiveEndpoint?.Address : null) ?? primaryEp?.Address ?? "";
        int epPort = (connected ? snap?.ActiveEndpoint?.Port : null) ?? primaryEp?.Port ?? 22;

        bool nameMatchesIp = !string.IsNullOrWhiteSpace(epAddr)
                             && string.Equals(host.Name.Trim(), epAddr.Trim(), StringComparison.OrdinalIgnoreCase);

        string addrLine = nameMatchesIp
            ? $"{host.Username} · 端口 {epPort}"
            : $"{host.Username}@{epAddr}{(epPort == 22 ? "" : $":{epPort}")}";

        if (!string.IsNullOrWhiteSpace(host.ProxyJump))
            addrLine += $" · 跳板 {host.ProxyJump}";
        if (!string.IsNullOrWhiteSpace(host.Profile.Hardware))
            addrLine += $" · {host.Profile.Hardware.Split('·')[0].Trim()}";

        return addrLine;
    }

    public static FleetDiskSummary BuildDiskSummary(HostSnapshot? snap)
    {
        var disks = (snap?.Disks ?? [])
            .Where(d => !d.Mount.StartsWith("/boot/efi", StringComparison.OrdinalIgnoreCase))
            .ToList();
        ulong total = disks.Aggregate(0UL, (acc, d) => acc + d.TotalBytes);
        ulong used = disks.Aggregate(0UL, (acc, d) => acc + d.UsedBytes);
        ulong free = total > used ? total - used : 0UL;
        double? usedPct = total > 0 ? (double)used * 100.0 / total : null;
        bool highUsage = disks.Any(d => d.Percent >= 90);

        string usedText = total > 0 ? FormatCompactBytes(used) : "—";
        string freeText = total > 0 ? FormatCompactBytes(free) : "—";

        string tooltip = "暂无磁盘采集数据";
        if (disks.Count > 0)
        {
            var lines = new List<string>
            {
                $"总容量：{DisplayFormatters.FormatBytes(total)}（已用 {DisplayFormatters.FormatBytes(used)} / 可用 {DisplayFormatters.FormatBytes(free)}）"
            };
            lines.AddRange(disks.Take(4).Select(d =>
                $"{d.Mount}: {DisplayFormatters.FormatBytes(d.UsedBytes)} / {DisplayFormatters.FormatBytes(d.TotalBytes)} ({d.Percent:F0}%)"));
            tooltip = string.Join("\n", lines);
        }

        return new FleetDiskSummary(disks.Count, total, used, free, usedPct, highUsage, usedText, freeText, tooltip);
    }

    public static string BuildComputeTooltip(HostSnapshot? snap, GpuUsage? gpu)
    {
        var lines = new List<string>();
        if (snap?.CpuPercent is not null)
        {
            string cores = snap.System?.CpuCores is not null ? $" ({snap.System.CpuCores} 核)" : "";
            lines.Add($"CPU 负载：{snap.CpuPercent:F1}%{cores}");
        }
        if (gpu?.UtilizationPercent is not null)
        {
            string temp = gpu.TemperatureC is not null ? $" · {gpu.TemperatureC:F0}°C" : "";
            lines.Add($"GPU 利用率：{gpu.UtilizationPercent:F0}%{temp} ({gpu.Name})");
        }
        return lines.Count > 0 ? string.Join("\n", lines) : "暂无实时负载数据";
    }

    public static string BuildMemoryTooltip(HostSnapshot? snap, GpuUsage? gpu)
    {
        var lines = new List<string>();
        if (snap?.Memory is { TotalBytes: > 0 } m)
            lines.Add($"内存：{DisplayFormatters.FormatBytes(m.UsedBytes)} / {DisplayFormatters.FormatBytes(m.TotalBytes)} ({m.Percent:F0}%)");
        if (gpu is { MemoryUsedMb: not null, MemoryTotalMb: > 0 })
        {
            double pct = gpu.MemoryUsedMb.Value * 100.0 / gpu.MemoryTotalMb.Value;
            lines.Add($"显存：{gpu.MemoryUsedMb.Value / 1024.0:F1} GiB / {gpu.MemoryTotalMb.Value / 1024.0:F1} GiB ({pct:F0}%)");
        }
        return lines.Count > 0 ? string.Join("\n", lines) : "暂无实时内存数据";
    }

    public static string FormatCompactSpeed(double? bytesPerSec)
    {
        if (bytesPerSec is null || double.IsNaN(bytesPerSec.Value) || bytesPerSec.Value < 0)
            return "—";
        double bps = bytesPerSec.Value;
        if (bps >= 1024.0 * 1024 * 1024) return $"{bps / (1024.0 * 1024 * 1024):F1} GB/s";
        if (bps >= 1024.0 * 1024) return $"{bps / (1024.0 * 1024):F1} MB/s";
        if (bps >= 1024.0) return $"{bps / 1024.0:F1} KB/s";
        return $"{bps:F0} B/s";
    }

    public static string FormatCompactTraffic(ulong bytes)
    {
        const double tib = 1024d * 1024 * 1024 * 1024;
        const double gib = 1024d * 1024 * 1024;
        const double mib = 1024d * 1024;
        if (bytes >= tib) return $"{bytes / tib:F1} TiB";
        if (bytes >= 100 * gib) return $"{bytes / gib:F0} GiB";
        if (bytes >= gib) return $"{bytes / gib:F1} GiB";
        if (bytes >= mib) return $"{bytes / mib:F0} MiB";
        return $"{bytes / 1024d:F0} KiB";
    }

    public static string FormatCompactBytes(ulong bytes)
    {
        const double tib = 1024d * 1024 * 1024 * 1024;
        const double gib = 1024d * 1024 * 1024;
        const double mib = 1024d * 1024;
        if (bytes >= tib) return $"{bytes / tib:F1} TiB";
        if (bytes >= gib) return $"{bytes / gib:F0} GiB";
        return $"{bytes / mib:F0} MiB";
    }

    public static string FormatCompactUptime(long? seconds)
    {
        if (seconds is null || seconds < 0)
            return "—";
        long s = seconds.Value;
        long days = s / 86400;
        long hours = (s % 86400) / 3600;
        long mins = (s % 3600) / 60;
        if (days >= 1) return $"{days}d";
        if (hours >= 1) return $"{hours}h";
        return $"{mins}m";
    }

    public static Border BuildCardDropOverlay(string hostName)
    {
        var overlay = new Border
        {
            Visibility = Visibility.Collapsed,
            CornerRadius = new CornerRadius(6),
            Margin = new Thickness(4),
            IsHitTestVisible = false,
            Opacity = 0.94
        };
        overlay.SetResourceReference(Border.BackgroundProperty, "CardBackgroundFillColorDefaultBrush");

        var grid = new Grid();
        var dashedRect = new Rectangle
        {
            RadiusX = 6,
            RadiusY = 6,
            StrokeThickness = 1.5,
            StrokeDashArray = [4, 3],
            Fill = Brushes.Transparent
        };
        dashedRect.SetResourceReference(Shape.StrokeProperty, "AccentFillColorDefaultBrush");
        grid.Children.Add(dashedRect);

        var center = new StackPanel
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        var icon = new SymbolIcon(SymbolRegular.ArrowUpload24)
        {
            FontSize = 22,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 0, 0, 6)
        };
        icon.SetResourceReference(Control.ForegroundProperty, "AccentFillColorDefaultBrush");
        center.Children.Add(icon);

        var title = CreateBodyStrongText($"松开鼠标，上传文件到 {hostName}");
        title.HorizontalAlignment = HorizontalAlignment.Center;
        center.Children.Add(title);

        grid.Children.Add(center);
        overlay.Child = grid;
        return overlay;
    }

    public static void AttachCardFileDrop(Card target, HostItem host, Border dropOverlay, Action<HostItem, string[]> onFilesDropped)
        => AttachFileDrop(target, host,
            onEnterVisual: () => { target.SetResourceReference(Control.BorderBrushProperty, "AccentFillColorDefaultBrush"); dropOverlay.Visibility = Visibility.Visible; },
            onResetVisual: () => { target.ClearValue(Control.BorderBrushProperty); dropOverlay.Visibility = Visibility.Collapsed; },
            onFilesDropped);

    public static void AttachRowFileDrop(Card target, HostItem host, Action<HostItem, string[]> onFilesDropped)
        => AttachFileDrop(target, host,
            onEnterVisual: () => { target.SetResourceReference(Control.BackgroundProperty, "SubtleFillColorTertiaryBrush"); target.SetResourceReference(Control.BorderBrushProperty, "AccentFillColorDefaultBrush"); },
            onResetVisual: () => { target.ClearValue(Control.BackgroundProperty); target.ClearValue(Control.BorderBrushProperty); },
            onFilesDropped);

    private static void AttachFileDrop(
        UIElement target, HostItem host, Action onEnterVisual, Action onResetVisual, Action<HostItem, string[]> onFilesDropped)
    {
        target.DragEnter += (_, e) =>
        {
            if (e.Data.GetDataPresent(DataFormats.FileDrop)) { e.Effects = DragDropEffects.Copy; onEnterVisual(); e.Handled = true; }
            else e.Effects = DragDropEffects.None;
        };
        target.DragOver += (_, e) => { e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None; e.Handled = true; };
        target.DragLeave += (_, _) => onResetVisual();
        target.Drop += (_, e) =>
        {
            onResetVisual();
            if (e.Data.GetDataPresent(DataFormats.FileDrop) && e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
            {
                e.Handled = true;
                onFilesDropped(host, files);
            }
        };
    }

    private static string ShortenFingerprint(string fp)
    {
        if (string.IsNullOrWhiteSpace(fp)) return "未知指纹";
        return fp.Length <= 22 ? fp : $"{fp[..18]}…";
    }

    private static string TruncateSingleLine(string text, int maxLen)
    {
        string single = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return single.Length <= maxLen ? single : $"{single[..(maxLen - 1)]}…";
    }
}
