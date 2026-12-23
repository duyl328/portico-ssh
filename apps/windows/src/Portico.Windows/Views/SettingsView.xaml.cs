using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using Portico.Windows.Dialogs;
using Portico.Windows.Models;
using Portico.Windows.Services;
using Portico.Windows.Themes;

namespace Portico.Windows.Views;

public partial class SettingsView : UserControl
{
    private DaemonClient? _client;
    private WindowsKeyStore? _keyStore;
    private TelemetryTracker? _telemetry;
    private UiPreferences _prefs = new();
    private List<TelemetryLogEntryModel> _logs = new();
    private bool _suppress;

    public event Action<string>? ToastRequested;
    public event Action<UiPreferences>? PreferencesChanged;
    public event Action? OpenVaultRequested;

    public SettingsView()
    {
        InitializeComponent();
    }

    public void Attach(DaemonClient client, WindowsKeyStore keyStore, TelemetryTracker telemetry, UiPreferences prefs)
    {
        _client = client;
        _keyStore = keyStore;
        _telemetry = telemetry;
        _prefs = prefs;
        SyncControlsFromPrefs();
        TxtKeystore.Text = keyStore.GetStatus().Label;
        TxtPipeInfo.Text = $"Named Pipe: {client.PipeEndpoint}";
    }

    public void SetHotkeyRegistered(bool ok)
    {
        TxtHotkeyStatus.Text = !_prefs.GlobalHotkeyEnabled
            ? "全局快捷键已关闭"
            : ok
                ? $"已注册全局快捷键（{_prefs.GlobalHotkeyPreset}），可在任意应用前一键呼出"
                : $"快捷键 {_prefs.GlobalHotkeyPreset} 被其它程序占用，请切换其它组合";
        TxtHotkeyStatus.SetResourceReference(TextBlock.ForegroundProperty,
            ok || !_prefs.GlobalHotkeyEnabled ? "TextSecondaryBrush" : "BadgeDangerFgBrush");
    }

    public void LoadQaFixture(UiPreferences prefs, List<TelemetryLogEntryModel> sampleLogs)
    {
        _prefs = prefs;
        _logs = sampleLogs;
        SyncControlsFromPrefs();
        TxtKeystore.Text = "Windows DPAPI 硬件级加密托管";
        TxtPipeInfo.Text = @"守护进程管道 \\.\pipe\portico-daemon-b4cb36e7764c8cd0";
        TxtHelpers.Text = "已内置静态 SFTP 组件：linux-x86_64 (390 KiB)、linux-aarch64 (376 KiB) · 支持 1Password SSH Agent";
        TxtAgents.Text = "Antigravity（已装 Skill & MCP） · Codex（已装 Skill & MCP） · Claude Code（已装 Skill & MCP）";
        TxtTelemetryStats.Text = "近 7 天本地统计：SSH 连接池复用率 94% · 142 次 AI 调用 · 0 次崩溃";
        RenderLogs();
    }

    private void SyncControlsFromPrefs()
    {
        _suppress = true;
        try
        {
            RadSys.IsChecked = _prefs.Appearance == "system";
            RadLight.IsChecked = _prefs.Appearance == "light";
            RadDark.IsChecked = _prefs.Appearance == "dark";
            ChkHotkey.IsChecked = _prefs.GlobalHotkeyEnabled;
            ChkMinimizeToTray.IsChecked = _prefs.MinimizeToTrayOnClose;
            ChkConfirmCloseTerminal.IsChecked = _prefs.ConfirmCloseRunningTerminal;
            ChkAiApprovalPopup.IsChecked = _prefs.AiApprovalPopupEnabled;
            ChkAutoRefresh.IsChecked = _prefs.AutoRefreshEnabled;
            SelectComboByTag(ExternalTerminalCombo, _prefs.ExternalTerminal);
            SelectComboByTag(DetailRefreshCombo, _prefs.DetailRefreshSeconds.ToString());
            SelectComboByTag(OverviewRefreshCombo, _prefs.OverviewRefreshSeconds.ToString());
            SelectComboByTag(ContainerRefreshCombo, _prefs.ContainerRefreshSeconds.ToString());
            SelectComboByTag(OfflineBackoffCombo, _prefs.OfflineBackoffSeconds.ToString());
            SelectComboByTag(SftpPolicyCombo, _prefs.SftpMissingPolicy);
            HotkeyPresetsPanel.Children.Clear();
            ChkWakeHeal.IsChecked = _prefs.AutoReconnectOnWake;
            RenderHotkeyPresets();
            RenderFontSizes();
            RenderSwatches();
        }
        finally
        {
            _suppress = false;
        }
    }

    private void RenderHotkeyPresets()
    {
        HotkeyPresetsPanel.Children.Clear();
        foreach (var preset in GlobalHotkeyService.Presets)
        {
            bool active = string.Equals(_prefs.GlobalHotkeyPreset, preset, StringComparison.OrdinalIgnoreCase);
            var rb = new RadioButton
            {
                Content = preset,
                GroupName = "HotkeyPresetGroup",
                Style = (Style)FindResource("SegmentedButton"),
                IsChecked = active,
                Padding = new Thickness(9, 4, 9, 4),
                FontSize = 11.5
            };
            rb.Checked += (_, _) =>
            {
                if (_suppress) return;
                _prefs.GlobalHotkeyPreset = preset;
                PreferencesChanged?.Invoke(_prefs);
            };
            HotkeyPresetsPanel.Children.Add(rb);
        }
    }

    private void RenderFontSizes()
    {
        FontSizePanel.Children.Clear();
        foreach (double sz in new[] { 11.0, 12.0, 13.0, 14.0, 16.0 })
        {
            bool active = Math.Abs(_prefs.TerminalFontSize - sz) < 0.1;
            var rb = new RadioButton
            {
                Content = $"{sz:F0}",
                GroupName = "TermFontSizeGroup",
                Style = (Style)FindResource("SegmentedButton"),
                IsChecked = active,
                Padding = new Thickness(9, 4, 9, 4),
                FontSize = 11.5
            };
            Typography.SetNumeralAlignment(rb, FontNumeralAlignment.Tabular);
            rb.Checked += (_, _) =>
            {
                if (_suppress) return;
                _prefs.TerminalFontSize = sz;
                PreferencesChanged?.Invoke(_prefs);
            };
            FontSizePanel.Children.Add(rb);
        }
    }

    private void RenderSwatches()
    {
        SwatchesPanel.Children.Clear();
        foreach (var pal in TerminalPalettes.All)
        {
            bool selected = string.Equals(_prefs.TerminalTheme, pal.Id, StringComparison.OrdinalIgnoreCase);
            var card = new Border
            {
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(10, 7, 10, 7),
                Margin = new Thickness(0, 0, 8, 8),
                Cursor = Cursors.Hand,
                BorderThickness = new Thickness(selected ? 1.5 : 1)
            };
            card.SetResourceReference(Border.BackgroundProperty, selected ? "NavSelectedBgBrush" : "CanvasSurfaceBgBrush");
            card.SetResourceReference(Border.BorderBrushProperty, selected ? "NavAccentBarBrush" : "CardOutlineBrush");
            if (!selected)
            {
                card.MouseEnter += (_, _) =>
                {
                    card.SetResourceReference(Border.BackgroundProperty, "NavHoverBgBrush");
                    card.SetResourceReference(Border.BorderBrushProperty, "CardOutlineHoverBrush");
                };
                card.MouseLeave += (_, _) =>
                {
                    card.SetResourceReference(Border.BackgroundProperty, "CanvasSurfaceBgBrush");
                    card.SetResourceReference(Border.BorderBrushProperty, "CardOutlineBrush");
                };
            }

            var sp = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            sp.Children.Add(new Border
            {
                Width = 18,
                Height = 18,
                CornerRadius = new CornerRadius(4),
                Margin = new Thickness(0, 0, 8, 0),
                Background = new SolidColorBrush(pal.Background),
                BorderBrush = new SolidColorBrush(pal.Accent),
                BorderThickness = new Thickness(1.5),
                Child = new Ellipse { Width = 6, Height = 6, Fill = new SolidColorBrush(pal.Accent) }
            });

            var titleBlock = new TextBlock
            {
                Text = pal.Title,
                FontSize = 12,
                FontWeight = selected ? FontWeights.SemiBold : FontWeights.Normal,
                VerticalAlignment = VerticalAlignment.Center
            };
            titleBlock.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
            sp.Children.Add(titleBlock);

            card.Child = sp;
            card.MouseLeftButtonDown += (_, _) =>
            {
                _prefs.TerminalTheme = pal.Id;
                RenderSwatches();
                PreferencesChanged?.Invoke(_prefs);
            };
            SwatchesPanel.Children.Add(card);
        }
    }

    public async Task RefreshAsync()
    {
        if (_client is null) return;
        try
        {
            var net = await _client.CallAsync<NetworkPolicyModel>("config.network.get");
            _suppress = true;
            try
            {
                ProbeTimeoutBox.Text = net.ProbeTimeoutMs.ToString();
                ConnectTimeoutBox.Text = net.ConnectTimeoutSecs.ToString();
                KeepaliveIntBox.Text = net.KeepaliveIntervalSecs.ToString();
                KeepaliveMaxBox.Text = net.KeepaliveCountMax.ToString();
                ChkPersistentTmux.IsChecked = net.PersistentTerminalTmux;
                SelectComboByTag(TmuxIdleTtlCombo, net.TmuxIdleTtlMins.ToString());
                TmuxIdleTtlRow.Visibility = net.PersistentTerminalTmux ? Visibility.Visible : Visibility.Collapsed;
            }
            finally
            {
                _suppress = false;
            }
        }
        catch { }

        try
        {
            var helpers = await _client.CallAsync<List<BundledHelperInfo>>("sftp.bundled_helpers");
            TxtHelpers.Text = helpers.Count == 0
                ? "当前开发构建未内嵌静态 SFTP 二进制 · 已启用 Windows 1Password / OpenSSH Agent 管道支持"
                : "内置 SFTP 助手：" + string.Join("、", helpers.Select(h => $"{h.Os}-{h.Arch} ({DisplayFormatters.FormatBytes(h.SizeBytes)})"));
        }
        catch { }

        try
        {
            var agents = await _client.CallAsync<List<DetectedAgentInfo>>("agent.detect");
            var detected = agents.Where(a => a.Detected).ToList();
            TxtAgents.Text = detected.Count == 0
                ? "未检测到已安装的 AI Agent（支持 Codex、Claude Code、Cursor、Antigravity）"
                : string.Join(" · ", detected.Select(a => $"{a.DisplayName}（{(a.SkillInstalled ? "Skill" : "未装")} / {(a.McpInstalled ? "MCP" : "未装")}）"));
        }
        catch { }

        try
        {
            var cfg = await _client.CallAsync<TelemetryConfigModel>("telemetry.config.get");
            _suppress = true;
            ChkVerbose.IsChecked = cfg.VerboseLogging;
            _suppress = false;
        }
        catch { }

        try
        {
            JsonNode? stats = await _client.CallRawAsync("telemetry.stats", new Dictionary<string, object?> { ["days"] = 7 });
            long calls = stats?["totals"]?["ai_calls"]?.GetValue<long>() ?? 0;
            long errors = stats?["totals"]?["errors"]?.GetValue<long>() ?? 0;
            long poolHits = stats?["totals"]?["ssh_pool_hits"]?.GetValue<long>() ?? 0;
            TxtTelemetryStats.Text = $"近 7 天本地统计：{calls} 次 AI 调用 · {poolHits} 次连接池复用 · {errors} 条错误";
        }
        catch { }

        await RefreshLogsAsync();
    }

    private async Task RefreshLogsAsync()
    {
        if (_telemetry is not null)
        {
            try
            {
                _logs = await _telemetry.ReadMergedLogsAsync(200);
                RenderLogs();
            }
            catch (Exception ex)
            {
                _telemetry.Logger.Warn("ui", "settings.refresh_logs_failed", ex.Message);
            }
            return;
        }
        if (_client is null) return;
        try
        {
            _logs = await _client.CallAsync<List<TelemetryLogEntryModel>>("telemetry.logs", new Dictionary<string, object?> { ["limit"] = 200 });
            RenderLogs();
        }
        catch { }
    }

    private void RenderLogs()
    {
        if (LogsPanel is null) return;
        LogsPanel.Children.Clear();

        string filterTag = (LogFilterCombo?.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "all";
        var items = filterTag switch
        {
            "gui" => _logs.Where(IsClientGuiEntry).ToList(),
            "daemon" => _logs.Where(l => !IsClientGuiEntry(l)).ToList(),
            "warn_error" => _logs.Where(l =>
                l.Level.Equals("error", StringComparison.OrdinalIgnoreCase)
                || l.Level.Equals("warn", StringComparison.OrdinalIgnoreCase)).ToList(),
            _ => _logs
        };

        if (items.Count == 0)
        {
            string emptyMsg = filterTag switch
            {
                "gui" => "暂无客户端 GUI 运行日志。",
                "daemon" => "暂无守护进程运行日志。",
                "warn_error" => "今日暂无告警或错误记录。",
                _ => "暂无运行日志。"
            };
            var empty = new TextBlock { Text = emptyMsg, FontSize = 12 };
            empty.SetResourceReference(TextBlock.ForegroundProperty, "TextTertiaryBrush");
            LogsPanel.Children.Add(empty);
            return;
        }

        var monoFont = (FontFamily)FindResource("MonoFont");
        foreach (var l in items.Take(200))
        {
            bool isGui = IsClientGuiEntry(l);
            var dp = new DockPanel { Margin = new Thickness(0, 0, 0, 5) };

            if (l.DurationMs is not null)
            {
                var d = new TextBlock
                {
                    Text = $"{l.DurationMs}ms",
                    FontSize = 10.5,
                    Margin = new Thickness(8, 0, 0, 0),
                    VerticalAlignment = VerticalAlignment.Center
                };
                Typography.SetNumeralAlignment(d, FontNumeralAlignment.Tabular);
                d.SetResourceReference(TextBlock.ForegroundProperty, "TextTertiaryBrush");
                DockPanel.SetDock(d, Dock.Right);
                dp.Children.Add(d);
            }

            var timeBlock = new TextBlock
            {
                Text = FormatLogTime(l.Ts),
                Width = 56,
                FontFamily = monoFont,
                FontSize = 10,
                VerticalAlignment = VerticalAlignment.Center
            };
            timeBlock.SetResourceReference(TextBlock.ForegroundProperty, "TextTertiaryBrush");
            DockPanel.SetDock(timeBlock, Dock.Left);
            dp.Children.Add(timeBlock);

            string lvlKey = l.Level.Equals("error", StringComparison.OrdinalIgnoreCase) ? "BadgeDangerFgBrush"
                : l.Level.Equals("warn", StringComparison.OrdinalIgnoreCase) ? "BadgeWarnFgBrush" : "TextTertiaryBrush";
            var lvl = new TextBlock
            {
                Text = l.Level.ToUpperInvariant(),
                Width = 44,
                FontFamily = monoFont,
                FontSize = 10,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center
            };
            lvl.SetResourceReference(TextBlock.ForegroundProperty, lvlKey);
            DockPanel.SetDock(lvl, Dock.Left);
            dp.Children.Add(lvl);

            var sourceBadgeText = new TextBlock
            {
                Text = isGui ? "GUI" : "Daemon",
                FontFamily = monoFont,
                FontSize = 9.5,
                FontWeight = FontWeights.SemiBold
            };
            sourceBadgeText.SetResourceReference(TextBlock.ForegroundProperty, isGui ? "GpuAccentBrush" : "TextSecondaryBrush");
            var sourceBadge = new Border
            {
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(5, 1, 5, 1),
                Margin = new Thickness(0, 0, 7, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Child = sourceBadgeText
            };
            sourceBadge.SetResourceReference(Border.BackgroundProperty, isGui ? "LatencyPillBgBrush" : "SegmentedTrackBgBrush");
            DockPanel.SetDock(sourceBadge, Dock.Left);
            dp.Children.Add(sourceBadge);

            string hostPart = string.IsNullOrWhiteSpace(l.Host) ? "" : $" @{l.Host}";
            string codePart = string.IsNullOrWhiteSpace(l.ErrorCode) ? "" : $" [{l.ErrorCode}]";
            string detailPart = string.IsNullOrWhiteSpace(l.Detail) ? "" : $" — {l.Detail}";
            var msgBlock = new TextBlock
            {
                Text = $"{l.Category}.{l.Event}{hostPart}{codePart}{detailPart}",
                FontFamily = monoFont,
                FontSize = 10.5,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            msgBlock.SetResourceReference(TextBlock.ForegroundProperty, "TextBodyBrush");
            dp.Children.Add(msgBlock);

            string fullTip =
                $"{l.Ts}  [{l.Level.ToUpperInvariant()}]  {(isGui ? "GUI" : "Daemon")} ({l.Source ?? "porticod"})\n"
                + $"Event: {l.Category}.{l.Event}"
                + (string.IsNullOrWhiteSpace(l.Host) ? "" : $"\nHost: {l.Host}")
                + (string.IsNullOrWhiteSpace(l.ErrorCode) ? "" : $"\nCode: {l.ErrorCode}")
                + (l.DurationMs is null ? "" : $"\nDuration: {l.DurationMs}ms")
                + (string.IsNullOrWhiteSpace(l.Detail) ? "" : $"\nDetail: {l.Detail}");
            dp.ToolTip = fullTip;
            LogsPanel.Children.Add(dp);
        }
    }

    private static bool IsClientGuiEntry(TelemetryLogEntryModel entry)
        => string.Equals(entry.Source, "windows-wpf", StringComparison.OrdinalIgnoreCase);

    private static string FormatLogTime(string? ts)
    {
        if (!string.IsNullOrWhiteSpace(ts)
            && DateTimeOffset.TryParse(ts, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dto))
        {
            return dto.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        }
        return "--:--:--";
    }

    private void OnAppearanceChecked(object sender, RoutedEventArgs e)
    {
        if (_suppress || sender is not RadioButton rb || rb.Tag is not string mode) return;
        _prefs.Appearance = mode;
        PreferencesChanged?.Invoke(_prefs);
    }

    private void OnHotkeyToggled(object sender, RoutedEventArgs e)
    {
        if (_suppress) return;
        _prefs.GlobalHotkeyEnabled = ChkHotkey.IsChecked == true;
        PreferencesChanged?.Invoke(_prefs);
    }

    private static void SelectComboByTag(ComboBox combo, string tag)
    {
        for (int i = 0; i < combo.Items.Count; i++)
        {
            if (combo.Items[i] is ComboBoxItem it && string.Equals(it.Tag?.ToString(), tag, StringComparison.OrdinalIgnoreCase))
            {
                combo.SelectedIndex = i;
                return;
            }
        }
        if (combo.Items.Count > 0) combo.SelectedIndex = 0;
    }

    private void OnBehaviorPrefChanged(object sender, RoutedEventArgs e)
    {
        if (_suppress) return;
        _prefs.MinimizeToTrayOnClose = ChkMinimizeToTray.IsChecked == true;
        _prefs.ConfirmCloseRunningTerminal = ChkConfirmCloseTerminal.IsChecked == true;
        _prefs.AiApprovalPopupEnabled = ChkAiApprovalPopup.IsChecked == true;
        _prefs.AutoRefreshEnabled = ChkAutoRefresh.IsChecked == true;
        PreferencesChanged?.Invoke(_prefs);
    }

    private void OnExternalTerminalChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppress || ExternalTerminalCombo.SelectedItem is not ComboBoxItem item || item.Tag is not string val) return;
        _prefs.ExternalTerminal = val;
        PreferencesChanged?.Invoke(_prefs);
    }

    private void OnRefreshIntervalChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppress) return;
        if (DetailRefreshCombo.SelectedItem is ComboBoxItem d && int.TryParse(d.Tag?.ToString(), out int dv)) _prefs.DetailRefreshSeconds = dv;
        if (OverviewRefreshCombo.SelectedItem is ComboBoxItem o && int.TryParse(o.Tag?.ToString(), out int ov)) _prefs.OverviewRefreshSeconds = ov;
        if (ContainerRefreshCombo.SelectedItem is ComboBoxItem c && int.TryParse(c.Tag?.ToString(), out int cv)) _prefs.ContainerRefreshSeconds = cv;
        if (OfflineBackoffCombo.SelectedItem is ComboBoxItem f && int.TryParse(f.Tag?.ToString(), out int fv)) _prefs.OfflineBackoffSeconds = fv;
        PreferencesChanged?.Invoke(_prefs);
    }

    private void OnSftpPolicyChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppress || SftpPolicyCombo.SelectedItem is not ComboBoxItem item || item.Tag is not string val) return;
        _prefs.SftpMissingPolicy = val;
        PreferencesChanged?.Invoke(_prefs);
    }

    private void OnWakeHealChanged(object sender, RoutedEventArgs e)
    {
        if (_suppress) return;
        _prefs.AutoReconnectOnWake = ChkWakeHeal.IsChecked == true;
        PreferencesChanged?.Invoke(_prefs);
    }

    private async void OnTmuxPolicyChanged(object sender, RoutedEventArgs e)
    {
        if (_suppress) return;
        bool enabled = ChkPersistentTmux.IsChecked == true;
        TmuxIdleTtlRow.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
        await SaveNetworkPolicyAsync(showToast: true);
    }

    private async void OnTmuxTtlSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppress) return;
        await SaveNetworkPolicyAsync(showToast: true);
    }

    private async void OnSaveNetworkClick(object sender, RoutedEventArgs e)
    {
        await SaveNetworkPolicyAsync(showToast: true);
    }

    private async Task SaveNetworkPolicyAsync(bool showToast)
    {
        if (_client is null) return;
        if (!ulong.TryParse(ProbeTimeoutBox.Text, out ulong probeMs)
            || !ulong.TryParse(ConnectTimeoutBox.Text, out ulong connS)
            || !ulong.TryParse(KeepaliveIntBox.Text, out ulong kaInt)
            || !uint.TryParse(KeepaliveMaxBox.Text, out uint kaMax))
        {
            ToastRequested?.Invoke("网络策略中包含无效数字");
            return;
        }
        ulong tmuxTtl = 480;
        if (TmuxIdleTtlCombo.SelectedItem is ComboBoxItem ttlItem
            && ulong.TryParse(ttlItem.Tag?.ToString(), out ulong parsedTtl))
        {
            tmuxTtl = parsedTtl;
        }
        try
        {
            await _client.CallRawAsync("config.network.set", new Dictionary<string, object?>
            {
                ["probe_timeout_ms"] = probeMs,
                ["connect_timeout_secs"] = connS,
                ["keepalive_interval_secs"] = kaInt,
                ["keepalive_count_max"] = kaMax,
                ["persistent_terminal_tmux"] = ChkPersistentTmux.IsChecked == true,
                ["tmux_idle_ttl_mins"] = tmuxTtl
            });
            if (showToast)
                ToastRequested?.Invoke("已保存连接与网络策略");
        }
        catch (Exception ex) { ToastRequested?.Invoke($"保存网络策略失败: {ex.Message}"); }
    }

    private async void OnResetPoolClick(object sender, RoutedEventArgs e)
    {
        if (_client is null) return;
        try
        {
            await _client.CallRawAsync("daemon.reset_pool");
            ToastRequested?.Invoke("已重置 SSH 连接池");
        }
        catch (Exception ex) { ToastRequested?.Invoke($"重置连接池失败: {ex.Message}"); }
    }

    private async void OnInstallAgentsClick(object sender, RoutedEventArgs e)
    {
        if (_client is null) return;
        BtnInstallAgents.IsEnabled = false;
        try
        {
            await _client.CallRawAsync("agent.install", new Dictionary<string, object?> { ["include_mcp"] = true });
            await RefreshAsync();
            ToastRequested?.Invoke("已将 Portico Skill 与 MCP 同步至本机 AI Agent");
        }
        catch (Exception ex) { ToastRequested?.Invoke($"同步 AI Agent 失败: {ex.Message}"); }
        finally { BtnInstallAgents.IsEnabled = true; }
    }

    private async void OnUninstallAgentsClick(object sender, RoutedEventArgs e)
    {
        if (_client is null) return;
        if (!ConfirmDialog.ShowConfirm(Window.GetWindow(this), "卸载 AI Agent 集成",
                "确定从本机已检测到的 AI Agent 中移除 Portico Skill 与 MCP 配置？",
                confirmLabel: "确认卸载", isDestructive: true))
            return;
        BtnUninstallAgents.IsEnabled = false;
        try
        {
            await _client.CallRawAsync("agent.uninstall", new Dictionary<string, object?>());
            await RefreshAsync();
            ToastRequested?.Invoke("已卸载本机 AI Agent 的 Portico 集成");
        }
        catch (Exception ex) { ToastRequested?.Invoke($"卸载集成失败: {ex.Message}"); }
        finally { BtnUninstallAgents.IsEnabled = true; }
    }

    private async void OnVerboseChanged(object sender, RoutedEventArgs e)
    {
        if (_suppress || _client is null) return;
        try
        {
            await _client.CallRawAsync("telemetry.config.set", new Dictionary<string, object?>
            {
                ["enabled"] = true,
                ["verbose_logging"] = ChkVerbose.IsChecked == true,
                ["retention_days"] = 14
            });
        }
        catch { }
    }

    private async void OnExportDiagClick(object sender, RoutedEventArgs e)
    {
        if (_telemetry is null) return;
        BtnExportDiag.IsEnabled = false;
        try
        {
            var result = await _telemetry.ExportDiagnosticBundleAsync(DiagNoteBox.Text);
            DiagNoteBox.Clear();
            string fileName = string.IsNullOrWhiteSpace(result.OutputPath)
                ? "portico-diag.zip"
                : System.IO.Path.GetFileName(result.OutputPath);
            string sizeText = DisplayFormatters.FormatBytes(result.BytesWritten);
            string filesText = result.FilesIncluded is > 0 ? $" · {result.FilesIncluded} 个文件" : "";
            string fallbackTag = result.IsOfflineFallback ? "（守护进程离线，已用本地兜底打包）" : "";
            ToastRequested?.Invoke($"已导出诊断包：{fileName}（{sizeText}{filesText}）{fallbackTag}");
        }
        catch (Exception ex)
        {
            _telemetry.Logger.Exception("ui", "settings.export_diag_failed", ex);
            ToastRequested?.Invoke($"导出诊断包失败: {ex.Message}");
        }
        finally { BtnExportDiag.IsEnabled = true; }
    }

    private void OnOpenLogsFolderClick(object sender, RoutedEventArgs e)
    {
        if (_client is null) return;
        string dir = System.IO.Path.Combine(_client.DataDir, "logs");
        Directory.CreateDirectory(dir);
        try { Process.Start(new ProcessStartInfo("explorer.exe", dir) { UseShellExecute = true }); }
        catch (Exception ex) { _telemetry?.Logger.Warn("ui", "settings.open_logs_folder_failed", ex.Message); }
    }

    private void OnOpenVaultClick(object sender, RoutedEventArgs e) => OpenVaultRequested?.Invoke();

    private void OnLogFilterComboChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || _suppress || LogsPanel is null) return;
        RenderLogs();
    }

    private async void OnRefreshLogsClick(object sender, RoutedEventArgs e) => await RefreshLogsAsync();
}
