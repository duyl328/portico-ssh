using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using Portico.Windows.Models;
using Wpf.Ui.Controls;
using TextBlock = System.Windows.Controls.TextBlock;
using TextBox = System.Windows.Controls.TextBox;
using UiButton = Wpf.Ui.Controls.Button;

namespace Portico.Windows.Views;

internal sealed record ContainerInspectCallbacks(
    Action<string, string> OnCopyText,
    Action<HostItem, string, string> OnOpenTerminal,
    Action<HostItem> OnOpenPortForward);

/// <summary>
/// Renders the structured Fluent 2 right-hand Container Inspector panel strictly using
/// the locked 5-level Type Ramp (12/14/16/20), 3-tier ink hierarchy (muted label + bright value),
/// quiet neutral configuration tags, <c>FluentTabular*Style</c> for all metrics/ports/paths/IDs,
/// and <c>FluentMonoCaptionStyle</c> exclusively for the Docker startup command code block.
/// </summary>
internal static class ContainerInspectPanelBuilder
{
    public static ContainerInspectInfoModel? TryParse(string rawJson)
    {
        try
        {
            var info = JsonSerializer.Deserialize<ContainerInspectInfoModel>(rawJson, PorticoJson.Options);
            if (info is null) return null;
            bool hasStructuredFields = !string.IsNullOrWhiteSpace(info.Image)
                || info.Mounts.Count > 0
                || info.PortBindings.Count > 0
                || info.NetworkEndpoints.Count > 0
                || info.GpuMemoryMb is not null;
            return hasStructuredFields ? info : null;
        }
        catch
        {
            return null;
        }
    }

    public static void Populate(
        Panel target,
        string rawJson,
        ContainerInspectInfoModel? parsedInfo,
        HostItem? inspectHost,
        ContainerInspectCallbacks cb)
    {
        target.Children.Clear();
        var info = parsedInfo ?? TryParse(rawJson);

        if (info is null)
        {
            RenderRawFallback(target, rawJson);
            return;
        }

        RenderSummaryBadges(target, info);
        RenderBasicConfig(target, info, inspectHost, cb);
        RenderPortBindings(target, info, inspectHost, cb);
        RenderMounts(target, info, cb);
        RenderNetworks(target, info, cb);
    }

    private static void RenderRawFallback(Panel target, string rawJson)
    {
        var box = new Border
        {
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10, 8, 10, 8)
        };
        box.SetResourceReference(Border.BackgroundProperty, "InsetSurfaceBgBrush");
        box.SetResourceReference(Border.BorderBrushProperty, "CardStrokeColorDefaultBrush");

        var rawBox = new TextBox
        {
            Text = rawJson,
            IsReadOnly = true,
            TextWrapping = TextWrapping.Wrap,
            BorderThickness = new Thickness(0),
            Background = Brushes.Transparent,
            FontSize = 12
        };
        rawBox.SetResourceReference(Control.FontFamilyProperty, "UiFont");
        rawBox.SetResourceReference(Control.ForegroundProperty, "TextFillColorPrimaryBrush");
        System.Windows.Documents.Typography.SetNumeralAlignment(rawBox, FontNumeralAlignment.Tabular);
        box.Child = rawBox;
        target.Children.Add(box);
    }

    private static void RenderSummaryBadges(Panel target, ContainerInspectInfoModel info)
    {
        var badges = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };

        if (!string.IsNullOrWhiteSpace(info.RestartPolicy))
            badges.Children.Add(CreateQuietTag($"重启策略: {info.RestartPolicy}", tabular: true));
        if (!string.IsNullOrWhiteSpace(info.SizeDisplay))
            badges.Children.Add(CreateQuietTag($"磁盘: {info.SizeDisplay}", tabular: true));
        if (info.GpuMemoryMb is > 0)
            badges.Children.Add(CreateQuietTag($"GPU 显存: {info.GpuMemoryMb} MiB", dotBrushKey: "GpuAccentBrush", tabular: true));

        if (badges.Children.Count > 0)
            target.Children.Add(badges);
    }

    private static void RenderBasicConfig(
        Panel target,
        ContainerInspectInfoModel info,
        HostItem? inspectHost,
        ContainerInspectCallbacks cb)
    {
        AddSectionHeader(target, "基础配置", topMargin: 4);

        if (!string.IsNullOrWhiteSpace(info.Image))
            AddKvBlock(target, "镜像", info.Image!, bodySize: true, cb);

        if (!string.IsNullOrWhiteSpace(info.FullId))
        {
            string displayId = info.FullId!.Length > 20 ? info.FullId[..20] : info.FullId;
            AddKvBlock(target, "容器 ID", displayId, bodySize: false, cb, copyValue: info.FullId);
        }

        if (!string.IsNullOrWhiteSpace(info.Command))
            AddStartupCommandCodeBlock(target, info.Command!, cb);

        if (!string.IsNullOrWhiteSpace(info.WorkingDir) && !string.IsNullOrWhiteSpace(info.StartedAt))
        {
            var twoCol = new Grid { Margin = new Thickness(0, 0, 0, 8) };
            twoCol.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            twoCol.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
            twoCol.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var left = BuildKvElement("工作目录", info.WorkingDir!, bodySize: false, cb);
            left.Margin = new Thickness(0);
            Grid.SetColumn(left, 0);
            twoCol.Children.Add(left);

            var right = BuildKvElement("启动时间", info.StartedAt!, bodySize: false, cb);
            right.Margin = new Thickness(0);
            Grid.SetColumn(right, 2);
            twoCol.Children.Add(right);

            target.Children.Add(twoCol);
        }
        else
        {
            if (!string.IsNullOrWhiteSpace(info.WorkingDir))
                AddKvBlock(target, "工作目录", info.WorkingDir!, bodySize: false, cb);
            if (!string.IsNullOrWhiteSpace(info.StartedAt))
                AddKvBlock(target, "启动时间", info.StartedAt!, bodySize: false, cb);
        }

        if (!string.IsNullOrWhiteSpace(info.ComposeProject))
        {
            string composeDisplay = string.IsNullOrWhiteSpace(info.ComposeDir)
                ? info.ComposeProject!
                : $"{info.ComposeProject} ({info.ComposeDir})";
            AddKvBlock(target, "Compose 项目", composeDisplay, bodySize: false, cb);
        }

        if (!string.IsNullOrWhiteSpace(info.ComposeDir) && inspectHost is not null)
        {
            var hostRef = inspectHost;
            string dir = info.ComposeDir!;
            var btnComposeDir = new UiButton
            {
                Content = "在编排目录打开终端",
                Appearance = ControlAppearance.Secondary,
                Icon = new SymbolIcon(SymbolRegular.WindowConsole20) { FontSize = 13 },
                Padding = new Thickness(10, 4, 10, 4),
                FontSize = 12,
                HorizontalAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(0, 0, 0, 8)
            };
            AutomationProperties.SetAutomationId(btnComposeDir, "BtnInspectComposeTerminal");
            btnComposeDir.Click += (_, _) =>
                cb.OnOpenTerminal(hostRef, $"cd '{dir.Replace("'", "'\\''")}' && exec \"${{SHELL:-/bin/sh}}\" -l", $"{hostRef.Name} · compose");
            target.Children.Add(btnComposeDir);
        }
    }

    private static void RenderPortBindings(
        Panel target,
        ContainerInspectInfoModel info,
        HostItem? inspectHost,
        ContainerInspectCallbacks cb)
    {
        if (info.PortBindings.Count == 0) return;

        AddSectionHeader(target, $"端口映射 ({info.PortBindings.Count})", topMargin: 8);
        var wrap = new WrapPanel { Margin = new Thickness(0, 0, 0, 6) };
        foreach (var p in info.PortBindings)
        {
            string hostPart = string.IsNullOrWhiteSpace(p.HostIp) ? $"{p.HostPort}" : $"{p.HostIp}:{p.HostPort}";
            string text = $"{hostPart} → {p.ContainerPort}";
            wrap.Children.Add(CreateQuietTag(text, fgKey: "TextFillColorPrimaryBrush", tabular: true, clickableCopy: text, cb: cb));
        }
        target.Children.Add(wrap);

        if (inspectHost is not null)
        {
            var hostRef = inspectHost;
            var btnFwd = new UiButton
            {
                Content = "配置端口转发…",
                Appearance = ControlAppearance.Secondary,
                Padding = new Thickness(10, 4, 10, 4),
                FontSize = 12,
                HorizontalAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(0, 0, 0, 8)
            };
            AutomationProperties.SetAutomationId(btnFwd, "BtnInspectPortForward");
            btnFwd.Click += (_, _) => cb.OnOpenPortForward(hostRef);
            target.Children.Add(btnFwd);
        }
    }

    private static void RenderMounts(
        Panel target,
        ContainerInspectInfoModel info,
        ContainerInspectCallbacks cb)
    {
        if (info.Mounts.Count == 0) return;

        AddSectionHeader(target, $"挂载卷 ({info.Mounts.Count})", topMargin: 8);
        foreach (var m in info.Mounts)
        {
            var box = new Border
            {
                CornerRadius = new CornerRadius(6),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(10, 8, 10, 8),
                Margin = new Thickness(0, 0, 0, 6)
            };
            box.SetResourceReference(Border.BackgroundProperty, "InsetSurfaceBgBrush");
            box.SetResourceReference(Border.BorderBrushProperty, "CardStrokeColorDefaultBrush");

            var sp = new StackPanel();
            var top = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Margin = new Thickness(0, 0, 0, 4),
                VerticalAlignment = VerticalAlignment.Center
            };

            // Both RW and RO are normal configuration flags: stay neutral quiet gray
            top.Children.Add(CreateQuietTag(
                m.ReadWrite ? "RW" : "RO",
                bold: true,
                margin: new Thickness(0, 0, 6, 0)));

            var typeBlock = FleetUiPrimitives.CreateCaptionText(m.MountType, muted: true);
            top.Children.Add(typeBlock);
            sp.Children.Add(top);

            string mountText = $"{m.Source}\n→ {m.Destination}";
            var pathBlock = FleetUiPrimitives.CreateCaptionText(mountText, mono: false, muted: false, tabular: true);
            pathBlock.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorPrimaryBrush");
            pathBlock.TextWrapping = TextWrapping.Wrap;
            pathBlock.Cursor = Cursors.Hand;
            pathBlock.ToolTip = "点击复制挂载路径";
            pathBlock.MouseLeftButtonDown += (_, _) => cb.OnCopyText($"{m.Source}:{m.Destination}", "已复制挂载路径");
            sp.Children.Add(pathBlock);

            box.Child = sp;
            target.Children.Add(box);
        }
    }

    private static void RenderNetworks(
        Panel target,
        ContainerInspectInfoModel info,
        ContainerInspectCallbacks cb)
    {
        if (info.NetworkEndpoints.Count == 0 && info.Networks.Count == 0) return;

        AddSectionHeader(target, "网络配置", topMargin: 8);
        if (info.NetworkEndpoints.Count > 0)
        {
            foreach (var n in info.NetworkEndpoints)
            {
                string gw = string.IsNullOrWhiteSpace(n.Gateway) ? "" : $" · 网关 {n.Gateway}";
                AddKvBlock(target, n.Network, $"{n.IpAddress}{gw}", bodySize: false, cb, copyValue: n.IpAddress);
            }
        }
        else
        {
            AddKvBlock(target, "所属网络", string.Join(", ", info.Networks), bodySize: false, cb);
        }
    }

    private static void AddStartupCommandCodeBlock(Panel target, string command, ContainerInspectCallbacks cb)
    {
        var sp = new StackPanel { Margin = new Thickness(0, 0, 0, 8) };
        sp.Children.Add(FleetUiPrimitives.CreateCaptionText("启动命令", muted: true));

        var codeBox = new Border
        {
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10, 8, 10, 8),
            Margin = new Thickness(0, 4, 0, 0),
            Cursor = Cursors.Hand,
            ToolTip = "点击复制启动命令"
        };
        codeBox.SetResourceReference(Border.BackgroundProperty, "InsetSurfaceBgBrush");
        codeBox.SetResourceReference(Border.BorderBrushProperty, "CardStrokeColorDefaultBrush");
        AutomationProperties.SetAutomationId(codeBox, "InspectStartupCommandBox");

        // Scope 2 of Phase 2 Font Purity: Docker startup command binds MonoFont (FluentMonoCaptionStyle)
        var cmdBlock = FleetUiPrimitives.CreateCaptionText(command, mono: true, muted: false);
        cmdBlock.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorPrimaryBrush");
        cmdBlock.TextWrapping = TextWrapping.Wrap;
        AutomationProperties.SetAutomationId(cmdBlock, "InspectStartupCommandText");

        codeBox.Child = cmdBlock;
        codeBox.MouseLeftButtonDown += (_, _) => cb.OnCopyText(command, "已复制启动命令");

        sp.Children.Add(codeBox);
        target.Children.Add(sp);
    }

    private static void AddSectionHeader(Panel target, string title, double topMargin)
    {
        var header = FleetUiPrimitives.CreateCaptionText(title, mono: false, muted: false, tabular: true);
        header.FontWeight = FontWeights.SemiBold;
        header.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
        header.Margin = new Thickness(0, topMargin, 0, 6);
        target.Children.Add(header);
    }

    private static void AddKvBlock(
        Panel target,
        string label,
        string value,
        bool bodySize,
        ContainerInspectCallbacks cb,
        string? copyValue = null)
        => target.Children.Add(BuildKvElement(label, value, bodySize, cb, copyValue));

    private static StackPanel BuildKvElement(
        string label,
        string value,
        bool bodySize,
        ContainerInspectCallbacks cb,
        string? copyValue = null)
    {
        var sp = new StackPanel { Margin = new Thickness(0, 0, 0, 8) };
        sp.Children.Add(FleetUiPrimitives.CreateCaptionText(label, muted: true));

        var valBlock = new TextBlock
        {
            Text = value,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 2, 0, 0),
            Cursor = Cursors.Hand,
            ToolTip = "点击复制"
        };
        valBlock.SetResourceReference(
            FrameworkElement.StyleProperty,
            bodySize ? "FluentTabularBodyStyle" : "FluentTabularCaptionStyle");
        valBlock.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorPrimaryBrush");
        string toCopy = copyValue ?? value;
        valBlock.MouseLeftButtonDown += (_, _) => cb.OnCopyText(toCopy, $"已复制 {label}");
        sp.Children.Add(valBlock);
        return sp;
    }

    private static Border CreateQuietTag(
        string text,
        string fgKey = "TextFillColorSecondaryBrush",
        string? dotBrushKey = null,
        bool bold = false,
        bool tabular = false,
        string? clickableCopy = null,
        ContainerInspectCallbacks? cb = null,
        Thickness? margin = null)
    {
        var pill = new Border
        {
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(7, 2, 7, 2),
            Margin = margin ?? new Thickness(0, 0, 6, 6),
            BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Center,
            Cursor = clickableCopy is not null ? Cursors.Hand : Cursors.Arrow,
            ToolTip = clickableCopy is not null ? "点击复制" : null,
            UseLayoutRounding = true,
            SnapsToDevicePixels = true
        };
        pill.SetResourceReference(Border.BackgroundProperty, dotBrushKey is null ? "QuietTierBgBrush" : "QuietLatencyBgBrush");
        pill.SetResourceReference(Border.BorderBrushProperty, "QuietTierBorderBrush");

        var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        if (!string.IsNullOrEmpty(dotBrushKey))
        {
            var dot = new Ellipse
            {
                Width = FleetUiPrimitives.StatusDotSize,
                Height = FleetUiPrimitives.StatusDotSize,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 5, 0)
            };
            dot.SetResourceReference(Shape.FillProperty, dotBrushKey);
            row.Children.Add(dot);
        }

        var lbl = FleetUiPrimitives.CreateCaptionText(text, mono: false, muted: false, tabular: tabular);
        lbl.FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal;
        lbl.SetResourceReference(TextBlock.ForegroundProperty, fgKey);
        row.Children.Add(lbl);

        pill.Child = row;
        if (clickableCopy is not null && cb is not null)
            pill.MouseLeftButtonDown += (_, _) => cb.OnCopyText(clickableCopy, $"已复制 {clickableCopy}");
        return pill;
    }
}
