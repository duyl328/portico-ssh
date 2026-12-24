using System.Diagnostics;
using System.IO;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using Portico.Windows.Dialogs;
using Portico.Windows.Models;
using Portico.Windows.Services;

namespace Portico.Windows.Views;

public partial class SettingsView : UserControl
{
    private DaemonClient? _client;
    private WindowsKeyStore? _keyStore;
    private TelemetryTracker? _telemetry;
    private IFluentDialogService? _dialogService;
    private UiPreferences _prefs = new();
    private List<TelemetryLogEntryModel> _logs = new();
    private bool _suppress;
    private bool _qaFixtureMode;

    public event Action<string>? ToastRequested;
    public event Action<UiPreferences>? PreferencesChanged;
    public event Action? OpenVaultRequested;

    public SettingsView()
    {
        InitializeComponent();
    }

    public void Attach(
        DaemonClient client,
        WindowsKeyStore keyStore,
        TelemetryTracker telemetry,
        UiPreferences prefs,
        IFluentDialogService? dialogService = null)
    {
        _client = client;
        _keyStore = keyStore;
        _telemetry = telemetry;
        _dialogService = dialogService;
        _prefs = prefs;
        _qaFixtureMode = false;
        SyncControlsFromPrefs();
        TxtKeystore.Text = keyStore.GetStatus().Label;
        TxtPipeInfo.Text = $"Named Pipe: {client.PipeEndpoint}";
    }

    private IFluentDialogService? ResolveDialogService() =>
        _dialogService ?? (Window.GetWindow(this) as MainWindow)?.DialogService;

    public void SetHotkeyRegistered(bool ok)
    {
        TxtHotkeyStatus.Text = !_prefs.GlobalHotkeyEnabled
            ? "全局快捷键已关闭"
            : ok
                ? $"已注册全局快捷键（{_prefs.GlobalHotkeyPreset}），可在任意应用前一键呼出"
                : $"快捷键 {_prefs.GlobalHotkeyPreset} 被其它程序占用，请切换其它组合";
        TxtHotkeyStatus.SetResourceReference(TextBlock.ForegroundProperty,
            ok || !_prefs.GlobalHotkeyEnabled ? "TextFillColorSecondaryBrush" : "StatusDangerBrush");
    }

    public void LoadQaFixture(UiPreferences prefs, List<TelemetryLogEntryModel> sampleLogs)
    {
        _qaFixtureMode = true;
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
            ChkLaunchAtLogin.IsChecked = _prefs.LaunchAtLogin;
            ChkSilentTrayMode.IsChecked = _prefs.SilentTrayMode;
            ChkMinimizeToTray.IsChecked = _prefs.MinimizeToTrayOnClose;
            ChkConfirmCloseTerminal.IsChecked = _prefs.ConfirmCloseRunningTerminal;
            ChkAiApprovalPopup.IsChecked = _prefs.AiApprovalPopupEnabled;
            ChkAutoRefresh.IsChecked = _prefs.AutoRefreshEnabled;
            ChkWakeHeal.IsChecked = _prefs.AutoReconnectOnWake;
            ChkPersistentTmux.IsChecked = _prefs.PersistentTerminalTmux;
            TmuxHealExpander.IsExpanded = _prefs.PersistentTerminalTmux;

            SelectComboByTag(ExternalTerminalCombo, _prefs.ExternalTerminal);
            SelectComboByTag(DetailRefreshCombo, _prefs.DetailRefreshSeconds.ToString());
            SelectComboByTag(OverviewRefreshCombo, _prefs.OverviewRefreshSeconds.ToString());
            SelectComboByTag(ContainerRefreshCombo, _prefs.ContainerRefreshSeconds.ToString());
            SelectComboByTag(OfflineBackoffCombo, _prefs.OfflineBackoffSeconds.ToString());
            SelectComboByTag(SftpPolicyCombo, _prefs.SftpMissingPolicy);
            SelectComboByTag(TmuxIdleTtlCombo, _prefs.TmuxIdleTtlMins.ToString());

            UpdateAutoStartDescription();
            UpdateNetworkSummary();
            RenderHotkeyPresets();
            RenderFontSizes();
            RenderSwatches();
        }
        finally
        {
            _suppress = false;
        }
    }

    private void UpdateAutoStartDescription()
    {
        TxtAutoStartStatus.Text = _prefs.LaunchAtLogin
            ? (_prefs.SilentTrayMode
                ? "已启用当前用户登录自启（HKCU Run · 静默驻留托盘 --background）"
                : "已启用当前用户登录自启（HKCU Run · 登录后打开主窗口）")
            : "通过当前用户注册表 (HKCU Run) 随 Windows 登录启动，默认关闭不强制";
    }

    private void UpdateNetworkSummary()
    {
        TxtNetworkSummary.Text =
            $"探测 {ProbeTimeoutBox.Text}ms · 连接 {ConnectTimeoutBox.Text}s · 保活 {KeepaliveIntBox.Text}s×{KeepaliveMaxBox.Text}";
    }

    private void RenderHotkeyPresets()
    {
        SettingsControlsBuilder.PopulateHotkeyPresets(
            HotkeyPresetsPanel,
            _prefs.GlobalHotkeyPreset,
            preset =>
            {
                if (_suppress) return;
                _prefs.GlobalHotkeyPreset = preset;
                PreferencesChanged?.Invoke(_prefs);
            });
    }

    private void RenderFontSizes()
    {
        SettingsControlsBuilder.PopulateFontSizes(
            FontSizePanel,
            _prefs.TerminalFontSize,
            sz =>
            {
                if (_suppress) return;
                _prefs.TerminalFontSize = sz;
                PreferencesChanged?.Invoke(_prefs);
            });
    }

    private void RenderSwatches()
    {
        SettingsControlsBuilder.PopulateTerminalSwatches(
            SwatchesPanel,
            _prefs.TerminalTheme,
            themeId =>
            {
                _prefs.TerminalTheme = themeId;
                RenderSwatches();
                PreferencesChanged?.Invoke(_prefs);
            });
    }

    public async Task RefreshAsync()
    {
        if (_client is null) return;
        if (!_qaFixtureMode && OperatingSystem.IsWindows())
        {
            var autoStart = WindowsAutoStartService.Query();
            _suppress = true;
            try
            {
                _prefs.LaunchAtLogin = autoStart.Enabled;
                if (autoStart.Enabled)
                    _prefs.SilentTrayMode = autoStart.SilentBackground;
                ChkLaunchAtLogin.IsChecked = _prefs.LaunchAtLogin;
                ChkSilentTrayMode.IsChecked = _prefs.SilentTrayMode;
                UpdateAutoStartDescription();
            }
            finally
            {
                _suppress = false;
            }
        }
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
                TmuxHealExpander.IsExpanded = net.PersistentTerminalTmux;
                _prefs.PersistentTerminalTmux = net.PersistentTerminalTmux;
                _prefs.TmuxIdleTtlMins = (int)Math.Min(net.TmuxIdleTtlMins, int.MaxValue);
                UpdateNetworkSummary();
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
        string filterTag = (LogFilterCombo?.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "all";
        SettingsControlsBuilder.PopulateLogs(LogsPanel, _logs, filterTag);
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

    private void OnAutoStartToggled(object sender, RoutedEventArgs e)
    {
        if (_suppress) return;
        bool desired = ChkLaunchAtLogin.IsChecked == true;
        if (!_qaFixtureMode && _client is not null)
        {
            var result = WindowsAutoStartService.Apply(desired, _prefs.SilentTrayMode);
            if (!result.Success)
            {
                _suppress = true;
                ChkLaunchAtLogin.IsChecked = _prefs.LaunchAtLogin;
                _suppress = false;
                ToastRequested?.Invoke($"设置登录自启失败：{result.ErrorMessage ?? "注册表写入受限"}");
                return;
            }
        }
        _prefs.LaunchAtLogin = desired;
        UpdateAutoStartDescription();
        PreferencesChanged?.Invoke(_prefs);
        if (!_qaFixtureMode)
        {
            ToastRequested?.Invoke(desired
                ? (_prefs.SilentTrayMode ? "已开启登录自启（后台静默托盘模式）" : "已开启登录时自动启动")
                : "已关闭登录时自动启动");
        }
    }

    private void OnSilentTrayToggled(object sender, RoutedEventArgs e)
    {
        if (_suppress) return;
        bool silent = ChkSilentTrayMode.IsChecked == true;
        _prefs.SilentTrayMode = silent;
        if (_prefs.LaunchAtLogin && !_qaFixtureMode && _client is not null)
        {
            var res = WindowsAutoStartService.Apply(launchAtLogin: true, silentTrayMode: silent);
            if (!res.Success)
                ToastRequested?.Invoke($"更新自启参数失败：{res.ErrorMessage ?? "注册表写入受限"}");
        }
        UpdateAutoStartDescription();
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
        _prefs.PersistentTerminalTmux = enabled;
        TmuxHealExpander.IsExpanded = enabled;
        PreferencesChanged?.Invoke(_prefs);
        await SaveNetworkPolicyAsync(showToast: true);
    }

    private async void OnTmuxTtlSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppress) return;
        if (TmuxIdleTtlCombo.SelectedItem is ComboBoxItem ttlItem
            && int.TryParse(ttlItem.Tag?.ToString(), out int parsedTtl))
        {
            _prefs.TmuxIdleTtlMins = parsedTtl;
            PreferencesChanged?.Invoke(_prefs);
        }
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
        ulong tmuxTtl = (ulong)Math.Max(0, _prefs.TmuxIdleTtlMins);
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
            UpdateNetworkSummary();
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
        var dialogService = ResolveDialogService();
        if (dialogService is null) return;
        if (!await ConfirmDialog.ShowConfirmAsync(dialogService, "卸载 AI Agent 集成",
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
                : Path.GetFileName(result.OutputPath);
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
        string dir = Path.Combine(_client.DataDir, "logs");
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
