using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using Portico.Windows.Models;
using Portico.Windows.Themes;
using SymbolIcon = Wpf.Ui.Controls.SymbolIcon;
using SymbolRegular = Wpf.Ui.Controls.SymbolRegular;
using UiButton = Wpf.Ui.Controls.Button;

namespace Portico.Windows.Views;

/// <summary>
/// Stateless Fluent 2 visual renderer for TerminalView chrome:
/// applies TerminalChromePalette to terminal bars without leaking overrides into Fluent 2 sidebars,
/// renders multi-session tabs, and paints the CONPTY status bar + 4-tier AI permission switcher.
/// </summary>
internal static class TerminalChromeRenderer
{
    public static void ApplyChromePalette(
        FrameworkElement root,
        Border topChromeBar,
        Border quickExecStrip,
        Border statusBarBorder,
        Panel terminalSurface,
        Panel splitPaneHost,
        TextBox outputBox,
        TextBox splitOutputBox,
        TerminalChromePalette chrome,
        double fontSize)
    {
        TerminalPalettes.ApplySurfaceResources(root.Resources, chrome);
        TerminalPalettes.ApplyChromeButtonOverrides(topChromeBar.Resources, chrome);
        TerminalPalettes.ApplyChromeButtonOverrides(quickExecStrip.Resources, chrome);
        TerminalPalettes.ApplyQuickInputOverrides(quickExecStrip.Resources, chrome);
        TerminalPalettes.ApplyChromeButtonOverrides(statusBarBorder.Resources, chrome);

        terminalSurface.Background = chrome.SurfaceBackground;
        splitPaneHost.Background = chrome.SurfaceBackground;
        outputBox.Foreground = chrome.SurfaceForeground;
        outputBox.FontSize = fontSize;
        splitOutputBox.Foreground = chrome.SurfaceForeground;
        splitOutputBox.FontSize = fontSize;
    }

    public static void RenderSessionTabs(
        Panel sessionTabsPanel,
        IReadOnlyList<TerminalTabSession> tabs,
        string? activeTabId,
        HostItem? fallbackHost,
        TerminalChromePalette chrome,
        FontFamily monoFont,
        Action<TerminalTabSession> onSelectTab,
        Action<string> onCloseTab)
    {
        sessionTabsPanel.Children.Clear();
        if (tabs.Count == 0)
        {
            var emptyText = new TextBlock
            {
                Text = fallbackHost is null ? "暂无活跃终端" : $"{fallbackHost.Name} · Quick Exec 就绪",
                FontSize = 12,
                Foreground = chrome.TextSecondary,
                VerticalAlignment = VerticalAlignment.Center
            };
            sessionTabsPanel.Children.Add(emptyText);
            return;
        }

        foreach (var tab in tabs)
        {
            bool active = tab.Id == activeTabId;
            var pill = new Border
            {
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(9, 4, 5, 4),
                Margin = new Thickness(0, 0, 4, 0),
                BorderThickness = new Thickness(1),
                BorderBrush = active ? chrome.TabActiveBorder : Brushes.Transparent,
                Cursor = Cursors.Hand,
                Background = active ? chrome.TabActiveBackground : Brushes.Transparent
            };
            AutomationProperties.SetAutomationId(pill, $"TerminalTab_{tab.Id}");
            pill.MouseEnter += (_, _) => { if (!active) pill.Background = chrome.HoverBackground; };
            pill.MouseLeave += (_, _) => { if (!active) pill.Background = Brushes.Transparent; };

            var sp = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            var dot = new Ellipse
            {
                Width = 6,
                Height = 6,
                Margin = new Thickness(0, 0, 6, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Fill = tab.IsDisconnected
                    ? chrome.ConPtyWarnForeground
                    : (tab.Pty is { IsRunning: false } ? chrome.TextMuted : chrome.ConPtyOnlineForeground)
            };
            sp.Children.Add(dot);

            var titleTb = new TextBlock
            {
                Text = tab.Title,
                FontSize = 12,
                FontFamily = monoFont,
                FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal,
                Foreground = active ? chrome.TextPrimary : chrome.TextSecondary,
                VerticalAlignment = VerticalAlignment.Center
            };
            Typography.SetNumeralAlignment(titleTb, FontNumeralAlignment.Tabular);
            sp.Children.Add(titleTb);

            var closeBtn = new Border
            {
                Width = 18,
                Height = 18,
                CornerRadius = new CornerRadius(4),
                Margin = new Thickness(6, 0, 0, 0),
                Background = Brushes.Transparent,
                Cursor = Cursors.Hand,
                ToolTip = "关闭会话",
                Child = new SymbolIcon(SymbolRegular.Dismiss12)
                {
                    FontSize = 11,
                    Foreground = chrome.TextSecondary,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
            };
            AutomationProperties.SetAutomationId(closeBtn, $"TerminalTabClose_{tab.Id}");
            closeBtn.MouseEnter += (_, _) => closeBtn.Background = chrome.HoverBackground;
            closeBtn.MouseLeave += (_, _) => closeBtn.Background = Brushes.Transparent;
            closeBtn.MouseLeftButtonDown += (_, ev) => { ev.Handled = true; onCloseTab(tab.Id); };
            sp.Children.Add(closeBtn);

            pill.Child = sp;
            pill.MouseLeftButtonDown += (_, _) => onSelectTab(tab);
            sessionTabsPanel.Children.Add(pill);
        }
    }

    public static void UpdateStatusBar(
        HostItem? host,
        HostSnapshot? snap,
        TerminalTabSession? tab,
        short termCols,
        short termRows,
        bool splitOpen,
        TerminalChromePalette chrome,
        Border badgeConPty,
        Ellipse dotStatusConnection,
        TextBlock txtConPtyLabel,
        TextBlock txtStatusEndpoint,
        TextBlock txtStatusDims,
        Border badgeSplitActive,
        UiButton btnDev,
        UiButton btnStg,
        UiButton btnProd,
        UiButton btnRo)
    {
        bool disconnected = tab is { IsDisconnected: true };
        bool running = tab?.Pty is { IsRunning: true };
        bool online = running || snap is { Reachable: true } || (tab is not null && !disconnected);

        if (disconnected)
        {
            badgeConPty.Background = chrome.ConPtyWarnBackground;
            dotStatusConnection.Fill = chrome.ConPtyWarnForeground;
            txtConPtyLabel.Foreground = chrome.ConPtyWarnForeground;
            txtConPtyLabel.Text = "CONPTY · 已断开";
        }
        else if (online)
        {
            badgeConPty.Background = chrome.ConPtyOnlineBackground;
            dotStatusConnection.Fill = chrome.ConPtyOnlineForeground;
            txtConPtyLabel.Foreground = chrome.ConPtyOnlineForeground;
            txtConPtyLabel.Text = "CONPTY";
        }
        else
        {
            badgeConPty.Background = chrome.PillTrackBackground;
            dotStatusConnection.Fill = chrome.TextMuted;
            txtConPtyLabel.Foreground = chrome.TextSecondary;
            txtConPtyLabel.Text = "CONPTY";
        }

        var ep = snap?.ActiveEndpoint ?? tab?.LastConnectPlan?.Endpoint;
        txtStatusEndpoint.Text = host is null
            ? "未连接"
            : ep is not null
                ? $"{host.Username}@{ep.Address}:{ep.Port} · {ep.RttMs}ms"
                : host.Endpoints.FirstOrDefault() is { } first
                    ? $"{host.Username}@{first.Address}:{first.Port}"
                    : host.Name;
        txtStatusDims.Text = $"{termCols} × {termRows}";
        badgeSplitActive.Visibility = splitOpen ? Visibility.Visible : Visibility.Collapsed;

        bool hasHost = host is not null;
        string activeTier = host?.EffectiveTier ?? HostTierHelper.Dev;
        string prodCompare = activeTier == HostTierHelper.Hardware ? HostTierHelper.Prod : activeTier;

        UpdateStatusTierButton(btnDev, HostTierHelper.Dev, activeTier, hasHost, chrome.ConPtyOnlineBackground, chrome.ConPtyOnlineForeground, chrome);
        UpdateStatusTierButton(btnStg, HostTierHelper.Staging, activeTier, hasHost, chrome.ConPtyAccentBackground, chrome.ConPtyAccentForeground, chrome);
        UpdateStatusTierButton(btnProd, HostTierHelper.Prod, prodCompare, hasHost, chrome.ConPtyWarnBackground, chrome.ConPtyWarnForeground, chrome);
        UpdateStatusTierButton(btnRo, HostTierHelper.ReadOnly, activeTier, hasHost, chrome.ConPtyDangerBackground, chrome.ConPtyDangerForeground, chrome);
    }

    private static void UpdateStatusTierButton(
        UiButton btn,
        string tier,
        string activeTier,
        bool enabled,
        SolidColorBrush activeBg,
        SolidColorBrush activeFg,
        TerminalChromePalette chrome)
    {
        bool selected = enabled && string.Equals(tier, activeTier, StringComparison.OrdinalIgnoreCase);
        btn.IsEnabled = enabled;
        btn.FontWeight = selected ? FontWeights.SemiBold : FontWeights.Normal;
        btn.ToolTip = $"{HostTierHelper.DisplayName(tier)} · {HostTierHelper.PresetSubtitle(tier)}";
        if (selected)
        {
            btn.Background = activeBg;
            btn.Foreground = activeFg;
        }
        else
        {
            btn.Background = Brushes.Transparent;
            btn.Foreground = enabled ? chrome.TextSecondary : chrome.TextMuted;
        }
    }
}
