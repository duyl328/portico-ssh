using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Portico.Windows.Controls;
using Portico.Windows.Models;
using Wpf.Ui.Controls;

namespace Portico.Windows.Views;

internal sealed record ApprovalCountdownTarget(
    ApprovalRecord Record,
    DateTimeOffset DeadlineUtc,
    System.Windows.Controls.TextBlock Label);

internal sealed record JitCountdownTarget(
    JitGrantModel Grant,
    System.Windows.Controls.TextBlock Label);

internal sealed record ApprovalCardCallbacks(
    Action<ApprovalRecord> OnOpenSudoPopup,
    Func<string, bool, Task> OnDecide,
    Func<string, Task> OnDecideWithJit,
    Func<string, Task> OnHandover);

/// <summary>
/// Builds native JIT InfoBar summaries, pending/historical approval Layer 2 cards with left 3px
/// semantic risk vertical bars (abolishing full-red borders), and local Agent sync cards.
/// </summary>
internal static class AiCenterApprovalsBuilder
{
    public const double RiskBarWidth = 3.0;

    public static string BuildSingleJitSummary(JitGrantModel grant)
    {
        var headParts = new List<string>
        {
            grant.Scope.DisplayLabel,
            grant.RemainingText,
            DisplayFormatters.FormatRiskLabel(grant.MaxRisk)
        };
        if (!string.IsNullOrWhiteSpace(grant.Source))
            headParts.Add($"来源: {grant.Source.Trim()}");

        var detailParts = new List<string>();
        if (!string.IsNullOrWhiteSpace(grant.Reason))
            detailParts.Add(grant.Reason.Trim());
        if (grant.AllowedPaths.Count > 0)
            detailParts.Add($"允许路径: {string.Join(", ", grant.AllowedPaths)}");

        string head = string.Join(" · ", headParts);
        return detailParts.Count > 0 ? $"{head}\n{string.Join(" · ", detailParts)}" : head;
    }

    public static string BuildMultiJitSummary(IReadOnlyList<JitGrantModel> active)
    {
        var soonest = active.OrderBy(g => g.ExpiresAt).First();
        return $"当前共 {active.Count} 项临时免审授权生效中，最早将于 {soonest.RemainingText} 到期。";
    }

    public static UIElement BuildJitGrantDetailRow(
        JitGrantModel grant,
        Func<string, Task> onRevoke,
        out JitCountdownTarget countdownTarget)
    {
        var grid = new Grid { Margin = new Thickness(0, 6, 0, 0) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var info = new StackPanel { Margin = new Thickness(0, 0, 10, 0) };
        var metaLine = new WrapPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

        var scopePill = AiCenterUiPrimitives.BuildNeutralTagPill(grant.Scope.DisplayLabel, tabular: true, bold: true);
        scopePill.Margin = new Thickness(0, 0, 6, 2);
        metaLine.Children.Add(scopePill);

        var remainingPill = AiCenterUiPrimitives.BuildTonePill(grant.RemainingText, "warning", out var remainingLabel, tabular: true);
        remainingPill.Margin = new Thickness(0, 0, 6, 2);
        metaLine.Children.Add(remainingPill);
        countdownTarget = new JitCountdownTarget(grant, remainingLabel);

        var riskPill = AiCenterUiPrimitives.BuildNeutralTagPill(DisplayFormatters.FormatRiskLabel(grant.MaxRisk), tabular: true);
        riskPill.Margin = new Thickness(0, 0, 8, 2);
        metaLine.Children.Add(riskPill);

        if (!string.IsNullOrWhiteSpace(grant.Source))
        {
            var srcTxt = new System.Windows.Controls.TextBlock
            {
                Text = $"来源：{grant.Source.Trim()}",
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 8, 2)
            };
            srcTxt.SetResourceReference(FrameworkElement.StyleProperty, "FluentCaptionStyle");
            metaLine.Children.Add(srcTxt);
        }

        info.Children.Add(metaLine);

        if (!string.IsNullOrWhiteSpace(grant.Reason) || grant.AllowedPaths.Count > 0)
        {
            var parts = new List<string>();
            if (!string.IsNullOrWhiteSpace(grant.Reason)) parts.Add(grant.Reason.Trim());
            if (grant.AllowedPaths.Count > 0) parts.Add($"允许路径：{string.Join(", ", grant.AllowedPaths)}");

            var detailTxt = new System.Windows.Controls.TextBlock
            {
                Text = string.Join(" · ", parts),
                TextTrimming = TextTrimming.CharacterEllipsis,
                ToolTip = string.Join(Environment.NewLine, parts),
                Margin = new Thickness(0, 3, 0, 0)
            };
            detailTxt.SetResourceReference(FrameworkElement.StyleProperty, "FluentCaptionMutedStyle");
            info.Children.Add(detailTxt);
        }

        Grid.SetColumn(info, 0);
        grid.Children.Add(info);

        var btnRevoke = new Wpf.Ui.Controls.Button
        {
            Content = "撤销",
            Appearance = ControlAppearance.Transparent,
            BorderThickness = new Thickness(0),
            Height = 28,
            Padding = new Thickness(10, 2, 10, 2),
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center
        };
        btnRevoke.SetResourceReference(Control.ForegroundProperty, "StatusDangerBrush");
        btnRevoke.Click += async (_, _) => await onRevoke(grant.Id);
        Grid.SetColumn(btnRevoke, 1);
        grid.Children.Add(btnRevoke);
        return grid;
    }

    public static Card BuildApprovalCard(
        ApprovalRecord rec,
        ApprovalCardCallbacks callbacks,
        out ApprovalCountdownTarget? countdownTarget)
    {
        countdownTarget = null;
        bool isPending = rec.State.Equals("pending", StringComparison.OrdinalIgnoreCase);
        bool isHighRisk = rec.Risk.Contains("high", StringComparison.OrdinalIgnoreCase);
        bool isDeny = rec.EffectiveEffect == PolicyEffectHelper.Deny;
        bool isHandoverOnly = rec.IsHandoverOnly;
        bool isSudoMode = rec.RequiresSudo && !isHandoverOnly && !isDeny;

        var card = AiCenterUiPrimitives.CreateLayer2Card(
            padding: isPending ? new Thickness(0) : new Thickness(14, 12, 14, 12),
            margin: new Thickness(0, 0, 0, 10));
        AutomationProperties.SetAutomationId(card, $"ApprovalCard_{rec.Id}");

        var sp = new StackPanel();
        sp.Children.Add(BuildApprovalHeader(rec, isPending, isHighRisk, isDeny));

        if (rec.RequiresSudo || rec.IsCountdownAuto || isHandoverOnly || !string.IsNullOrWhiteSpace(rec.MatchedRule))
            sp.Children.Add(BuildApprovalTags(rec, isPending, isHandoverOnly, out countdownTarget));

        sp.Children.Add(AiCenterUiPrimitives.BuildCommandCodeBox(
            rec.Command, new Thickness(10, 8, 10, 8), new Thickness(0, 0, 0, 8), wrap: true, "AiCommandCodeBox"));

        if (!string.IsNullOrWhiteSpace(rec.Reason))
        {
            var reasonText = new System.Windows.Controls.TextBlock
            {
                Text = rec.Reason,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, isPending ? 8 : 0)
            };
            reasonText.SetResourceReference(FrameworkElement.StyleProperty, "FluentCaptionStyle");
            sp.Children.Add(reasonText);
        }

        if (!isPending)
        {
            card.Content = sp;
            return card;
        }

        AppendPendingHintAndActions(sp, rec, isSudoMode, isHandoverOnly, isDeny, callbacks);

        var layout = new Grid();
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(RiskBarWidth) });
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        string barBrushKey = (isHighRisk || rec.RequiresSudo || isDeny)
            ? "StatusDangerBrush"
            : isHandoverOnly ? "HandoverBrush" : "StatusWarnBrush";
        var riskBar = new Border
        {
            Width = RiskBarWidth,
            CornerRadius = new CornerRadius(3, 0, 0, 3),
            VerticalAlignment = VerticalAlignment.Stretch,
            UseLayoutRounding = true,
            SnapsToDevicePixels = true
        };
        riskBar.SetResourceReference(Border.BackgroundProperty, barBrushKey);
        AutomationProperties.SetAutomationId(riskBar, $"ApprovalRiskBar_{rec.Id}");
        Grid.SetColumn(riskBar, 0);
        layout.Children.Add(riskBar);

        sp.Margin = new Thickness(14, 12, 14, 12);
        Grid.SetColumn(sp, 1);
        layout.Children.Add(sp);
        card.Content = layout;
        return card;
    }

    public static Card BuildAgentCard(DetectedAgentInfo ag, Func<List<string>, Task> onInstall)
    {
        var card = AiCenterUiPrimitives.CreateLayer2Card(new Thickness(16, 12, 16, 12), new Thickness(0, 0, 0, 8));
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var left = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) };
        var titleRow = new Grid { VerticalAlignment = VerticalAlignment.Center };
        titleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        titleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var icon = new SymbolIcon(AiCenterUiPrimitives.ResolveAgentIcon(ag.Id))
        {
            FontSize = 15,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0)
        };
        icon.SetResourceReference(Control.ForegroundProperty, "TextFillColorSecondaryBrush");
        Grid.SetColumn(icon, 0);
        titleRow.Children.Add(icon);

        var nameBlock = new System.Windows.Controls.TextBlock
        {
            Text = ag.DisplayName,
            TextTrimming = TextTrimming.CharacterEllipsis,
            ToolTip = ag.DisplayName
        };
        nameBlock.SetResourceReference(FrameworkElement.StyleProperty, "FluentBodyStrongStyle");
        Grid.SetColumn(nameBlock, 1);
        titleRow.Children.Add(nameBlock);
        left.Children.Add(titleRow);

        string subText = ag.Detected
            ? (string.IsNullOrWhiteSpace(ag.BaseDir) ? $"已检测到本机配置 ({ag.Id})" : $"已检测到本机配置 ({ag.Id}) · {ag.BaseDir}")
            : $"未检测到目录 ({ag.Id})";
        var subBlock = new System.Windows.Controls.TextBlock
        {
            Text = subText,
            TextTrimming = TextTrimming.CharacterEllipsis,
            ToolTip = subText,
            Margin = new Thickness(23, 2, 0, 0)
        };
        subBlock.SetResourceReference(FrameworkElement.StyleProperty, "FluentCaptionMutedStyle");
        left.Children.Add(subBlock);

        Grid.SetColumn(left, 0);
        grid.Children.Add(left);

        var right = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var skillPill = ag.SkillInstalled
            ? AiCenterUiPrimitives.BuildQuietOnlinePill("Skill 已装", tabular: false)
            : AiCenterUiPrimitives.BuildNeutralTagPill("Skill 未装", muted: true);
        skillPill.Margin = new Thickness(0, 0, 6, 0);
        right.Children.Add(skillPill);

        var mcpPill = ag.McpInstalled
            ? AiCenterUiPrimitives.BuildQuietOnlinePill("MCP 已装", tabular: false)
            : AiCenterUiPrimitives.BuildNeutralTagPill("MCP 未装", muted: true);
        mcpPill.Margin = new Thickness(0, 0, 8, 0);
        right.Children.Add(mcpPill);

        bool bothInstalled = ag.SkillInstalled && ag.McpInstalled;
        var btnSync = new Wpf.Ui.Controls.Button
        {
            Content = bothInstalled ? "重新同步" : "安装集成",
            Appearance = bothInstalled ? ControlAppearance.Transparent : ControlAppearance.Primary,
            BorderThickness = bothInstalled ? new Thickness(0) : new Thickness(1),
            Height = 30,
            Padding = new Thickness(10, 4, 10, 4),
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center
        };
        btnSync.Click += async (_, _) => await onInstall([ag.Id]);
        right.Children.Add(btnSync);

        Grid.SetColumn(right, 1);
        grid.Children.Add(right);
        card.Content = grid;
        return card;
    }

    public static DateTimeOffset ResolveCountdownDeadline(ApprovalRecord rec)
    {
        double totalSecs = Math.Max(1.0, rec.CountdownSecs ?? 0);
        if (!string.IsNullOrWhiteSpace(rec.CreatedAt) &&
            DateTimeOffset.TryParse(
                rec.CreatedAt,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var createdAt))
        {
            return createdAt.AddSeconds(totalSecs);
        }
        return DateTimeOffset.UtcNow.AddSeconds(totalSecs);
    }

    public static int ComputeRemainingSeconds(DateTimeOffset deadlineUtc, ulong fallbackTotalSecs)
    {
        double rem = (deadlineUtc - DateTimeOffset.UtcNow).TotalSeconds;
        if (double.IsNaN(rem) || double.IsInfinity(rem))
            return (int)Math.Max(0, fallbackTotalSecs);
        return Math.Max(0, (int)Math.Ceiling(rem));
    }

    private static Grid BuildApprovalHeader(ApprovalRecord rec, bool isPending, bool isHighRisk, bool isDeny)
    {
        var topGrid = new Grid { Margin = new Thickness(0, 0, 0, 8) };
        topGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        topGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var leftGrid = new Grid { Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
        leftGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        leftGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var tierBadge = HostTierBadgeFactory.Create(rec.EffectiveHostTier, compact: true);
        tierBadge.Margin = new Thickness(0, 0, 7, 0);
        Grid.SetColumn(tierBadge, 0);
        leftGrid.Children.Add(tierBadge);

        string sourceLabel = string.IsNullOrWhiteSpace(rec.Source) ? "AI Agent" : rec.Source.Trim();
        var title = new System.Windows.Controls.TextBlock
        {
            Text = $"{rec.HostName} · {sourceLabel}",
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            ToolTip = $"{rec.HostName} · {sourceLabel}"
        };
        title.SetResourceReference(FrameworkElement.StyleProperty, "FluentTabularBodyStrongStyle");
        Grid.SetColumn(title, 1);
        leftGrid.Children.Add(title);

        Grid.SetColumn(leftGrid, 0);
        topGrid.Children.Add(leftGrid);

        string stateTone = isPending && (isHighRisk || rec.RequiresSudo || isDeny)
            ? "danger"
            : DisplayFormatters.ResolveAiStatusTone(rec.State);
        var statePill = AiCenterUiPrimitives.BuildTonePill(
            $"{DisplayFormatters.FormatRiskLabel(rec.Risk)} · {DisplayFormatters.FormatApprovalStateLabel(rec.State)}",
            stateTone,
            tabular: true);
        Grid.SetColumn(statePill, 1);
        topGrid.Children.Add(statePill);
        return topGrid;
    }

    private static WrapPanel BuildApprovalTags(
        ApprovalRecord rec,
        bool isPending,
        bool isHandoverOnly,
        out ApprovalCountdownTarget? countdownTarget)
    {
        countdownTarget = null;
        var tagRow = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 8) };

        if (rec.RequiresSudo)
        {
            var sudoPill = AiCenterUiPrimitives.BuildTonePill("SUDO", "danger", tabular: false);
            sudoPill.Margin = new Thickness(0, 0, 6, 2);
            tagRow.Children.Add(sudoPill);
        }

        if (rec.IsCountdownAuto)
        {
            var deadline = ResolveCountdownDeadline(rec);
            int remainingSecs = ComputeRemainingSeconds(deadline, rec.CountdownSecs ?? 0);
            var cdPill = AiCenterUiPrimitives.BuildTonePill($"倒计时 {remainingSecs}s", "warning", out var cdLabel, tabular: true);
            cdPill.Margin = new Thickness(0, 0, 6, 2);
            AutomationProperties.SetAutomationId(cdLabel, $"ApprovalCountdown_{rec.Id}");
            tagRow.Children.Add(cdPill);
            if (isPending)
                countdownTarget = new ApprovalCountdownTarget(rec, deadline, cdLabel);
        }

        if (isHandoverOnly)
        {
            var hoPill = AiCenterUiPrimitives.BuildTonePill("仅限移交终端", "handover", tabular: false);
            hoPill.Margin = new Thickness(0, 0, 6, 2);
            tagRow.Children.Add(hoPill);
        }

        if (!string.IsNullOrWhiteSpace(rec.MatchedRule))
        {
            var rulePill = AiCenterUiPrimitives.BuildNeutralTagPill($"命中规则: {rec.MatchedRule.Trim()}", tabular: true);
            rulePill.Margin = new Thickness(0, 0, 6, 2);
            tagRow.Children.Add(rulePill);
        }

        return tagRow;
    }

    private static void AppendPendingHintAndActions(
        StackPanel sp,
        ApprovalRecord rec,
        bool isSudoMode,
        bool isHandoverOnly,
        bool isDeny,
        ApprovalCardCallbacks callbacks)
    {
        if (isSudoMode || isHandoverOnly)
        {
            var hint = new System.Windows.Controls.TextBlock
            {
                Text = isSudoMode
                    ? "此命令需要 sudo 提权，请打开审批窗输入 sudo 密码或移交终端人工执行。"
                    : "安全策略要求该命令仅限移交终端人工执行。",
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 8)
            };
            hint.SetResourceReference(FrameworkElement.StyleProperty, "FluentCaptionStyle");
            hint.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, isSudoMode ? "StatusDangerBrush" : "HandoverBrush");
            sp.Children.Add(hint);
        }

        var footer = new DockPanel { Margin = new Thickness(0, 2, 0, 0) };
        var btnReject = new Wpf.Ui.Controls.Button
        {
            Content = "拒绝",
            Appearance = ControlAppearance.Transparent,
            BorderThickness = new Thickness(0),
            Height = 30,
            Padding = new Thickness(8, 4, 8, 4),
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center
        };
        btnReject.SetResourceReference(Control.ForegroundProperty, "StatusDangerBrush");
        AutomationProperties.SetAutomationId(btnReject, $"BtnApprovalReject_{rec.Id}");
        btnReject.Click += async (_, _) => await callbacks.OnDecide(rec.Id, false);
        DockPanel.SetDock(btnReject, Dock.Left);
        footer.Children.Add(btnReject);

        var rightBtns = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center
        };

        var btnHandover = new Wpf.Ui.Controls.Button
        {
            Content = isHandoverOnly ? "移交终端执行" : "终端接管",
            Appearance = isHandoverOnly ? ControlAppearance.Primary : ControlAppearance.Secondary,
            Height = 30,
            Padding = new Thickness(10, 4, 10, 4),
            FontSize = 12,
            Margin = new Thickness(6, 0, 0, 0)
        };
        AutomationProperties.SetAutomationId(btnHandover, $"BtnApprovalHandover_{rec.Id}");
        btnHandover.Click += async (_, _) => await callbacks.OnHandover(rec.Id);
        rightBtns.Children.Add(btnHandover);

        if (isSudoMode)
        {
            var btnOpenSudo = new Wpf.Ui.Controls.Button
            {
                Content = "打开审批窗输入 sudo",
                Appearance = ControlAppearance.Primary,
                Icon = new SymbolIcon(SymbolRegular.Key20) { FontSize = 14 },
                Height = 30,
                Padding = new Thickness(11, 4, 11, 4),
                FontSize = 12,
                Margin = new Thickness(6, 0, 0, 0)
            };
            AutomationProperties.SetAutomationId(btnOpenSudo, $"BtnApprovalSudo_{rec.Id}");
            btnOpenSudo.Click += (_, _) => callbacks.OnOpenSudoPopup(rec);
            rightBtns.Children.Add(btnOpenSudo);
        }
        else if (!isHandoverOnly && !isDeny)
        {
            if (rec.CanGrantJit)
            {
                var btnApproveJit = new Wpf.Ui.Controls.Button
                {
                    Content = "批准 + 15m JIT",
                    Appearance = ControlAppearance.Secondary,
                    Height = 30,
                    Padding = new Thickness(10, 4, 10, 4),
                    FontSize = 12,
                    Margin = new Thickness(6, 0, 0, 0),
                    ToolTip = "批准本次操作，并在 15 分钟内对该主机 L2 受控操作免审"
                };
                AutomationProperties.SetAutomationId(btnApproveJit, $"BtnApprovalJit_{rec.Id}");
                btnApproveJit.Click += async (_, _) => await callbacks.OnDecideWithJit(rec.Id);
                rightBtns.Children.Add(btnApproveJit);
            }

            var btnApprove = new Wpf.Ui.Controls.Button
            {
                Content = "批准执行",
                Appearance = ControlAppearance.Primary,
                Height = 30,
                Padding = new Thickness(12, 4, 12, 4),
                FontSize = 12,
                Margin = new Thickness(6, 0, 0, 0)
            };
            AutomationProperties.SetAutomationId(btnApprove, $"BtnApprovalApprove_{rec.Id}");
            btnApprove.Click += async (_, _) => await callbacks.OnDecide(rec.Id, true);
            rightBtns.Children.Add(btnApprove);
        }

        footer.Children.Add(rightBtns);
        sp.Children.Add(footer);
    }
}
