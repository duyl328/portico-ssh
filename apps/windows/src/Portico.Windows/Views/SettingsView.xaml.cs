using System.Diagnostics;
using System.IO;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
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
            ? "Global hotkey disabled"
            : ok
                ? $"Registered globally ({_prefs.GlobalHotkeyPreset}) — summon/hide Portico from any app"
                : $"Conflict detected for {_prefs.GlobalHotkeyPreset} — pick another preset";
        TxtHotkeyStatus.Foreground = (Brush)FindResource(ok || !_prefs.GlobalHotkeyEnabled ? "TextMutedBrush" : "DangerBrush");
    }

    public void LoadQaFixture(UiPreferences prefs, List<TelemetryLogEntryModel> sampleLogs)
    {
        _prefs = prefs;
        _logs = sampleLogs;
        SyncControlsFromPrefs();
        TxtKeystore.Text = "Windows DPAPI (CurrentUser Encrypted)";
        TxtPipeInfo.Text = @"Named Pipe: \\.\pipe\portico-daemon-b4cb36e7764c8cd0";
        TxtHelpers.Text = "Bundled static SFTP helpers: linux-x86_64 (390 KiB) · linux-aarch64 (376 KiB)";
        TxtAgents.Text = "Antigravity [Skill/MCP] · OpenAI Codex [Skill/MCP] · Claude Code [Skill/MCP]";
        TxtTelemetryStats.Text = "7d summary · SSH pool reuse 94% · 142 AI calls · ~68% tokens saved · 0 crashes";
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
            var btn = new Button
            {
                Content = preset,
                Style = (Style)FindResource(active ? "PrimaryButton" : "SecondaryButton"),
                Padding = new Thickness(9, 3.5, 9, 3.5),
                FontSize = 11,
                FontFamily = (FontFamily)FindResource("MonoFont"),
                Margin = new Thickness(4, 0, 0, 0)
            };
            btn.Click += (_, _) =>
            {
                _prefs.GlobalHotkeyPreset = preset;
                RenderHotkeyPresets();
                PreferencesChanged?.Invoke(_prefs);
            };
            HotkeyPresetsPanel.Children.Add(btn);
        }
    }

    private void RenderFontSizes()
    {
        FontSizePanel.Children.Clear();
        foreach (double sz in new[] { 11.0, 12.0, 13.0, 14.0, 16.0 })
        {
            bool active = Math.Abs(_prefs.TerminalFontSize - sz) < 0.1;
            var btn = new Button
            {
                Content = $"{sz:F0}px",
                Style = (Style)FindResource(active ? "PrimaryButton" : "SecondaryButton"),
                Padding = new Thickness(8, 3, 8, 3),
                FontSize = 11,
                FontFamily = (FontFamily)FindResource("MonoFont"),
                Margin = new Thickness(4, 0, 0, 0)
            };
            btn.Click += (_, _) =>
            {
                _prefs.TerminalFontSize = sz;
                RenderFontSizes();
                PreferencesChanged?.Invoke(_prefs);
            };
            FontSizePanel.Children.Add(btn);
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
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(10, 7, 10, 7),
                Margin = new Thickness(0, 0, 8, 8),
                Cursor = Cursors.Hand,
                Background = (Brush)FindResource(selected ? "SurfaceSelectedBrush" : "SurfaceAltBgBrush"),
                BorderBrush = (Brush)FindResource(selected ? "TextPrimaryBrush" : "BorderSubtleBrush"),
                BorderThickness = new Thickness(selected ? 1.5 : 1)
            };
            var sp = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            sp.Children.Add(new Border
            {
                Width = 18, Height = 18, CornerRadius = new CornerRadius(4), Margin = new Thickness(0, 0, 8, 0),
                Background = new SolidColorBrush(pal.Background),
                BorderBrush = new SolidColorBrush(pal.Accent),
                BorderThickness = new Thickness(1.5),
                Child = new Ellipse { Width = 6, Height = 6, Fill = new SolidColorBrush(pal.Accent) }
            });
            sp.Children.Add(new TextBlock
            {
                Text = pal.Title, FontSize = 11.5, FontWeight = selected ? FontWeights.SemiBold : FontWeights.Normal,
                Foreground = (Brush)FindResource("TextPrimaryBrush"), VerticalAlignment = VerticalAlignment.Center
            });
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
            ProbeTimeoutBox.Text = net.ProbeTimeoutMs.ToString();
            ConnectTimeoutBox.Text = net.ConnectTimeoutSecs.ToString();
            KeepaliveIntBox.Text = net.KeepaliveIntervalSecs.ToString();
            KeepaliveMaxBox.Text = net.KeepaliveCountMax.ToString();
        }
        catch { }

        try
        {
            var helpers = await _client.CallAsync<List<BundledHelperInfo>>("sftp.bundled_helpers");
            TxtHelpers.Text = helpers.Count == 0
                ? "Bundled static SFTP helpers: none bundled in this dev build"
                : "Bundled SFTP helpers: " + string.Join(" · ", helpers.Select(h => $"{h.Os}-{h.Arch} ({DisplayFormatters.FormatBytes(h.SizeBytes)})"));
        }
        catch { }

        try
        {
            var agents = await _client.CallAsync<List<DetectedAgentInfo>>("agent.detect");
            var detected = agents.Where(a => a.Detected).ToList();
            TxtAgents.Text = detected.Count == 0
                ? "No local AI agents detected (Codex, Claude Code, Cursor, Antigravity)."
                : string.Join(" · ", detected.Select(a => $"{a.DisplayName} [{(a.SkillInstalled ? "Skill" : "—")}/{(a.McpInstalled ? "MCP" : "—")}]"));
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
            TxtTelemetryStats.Text = $"7d local stats · {calls} AI calls · {poolHits} pooled SSH reuses · {errors} errors";
        }
        catch { }

        await RefreshLogsAsync();
    }

    private async Task RefreshLogsAsync()
    {
        if (_client is null) return;
        try
        {
            _logs = await _client.CallAsync<List<TelemetryLogEntryModel>>("telemetry.logs", new Dictionary<string, object?> { ["limit"] = 40 });
            RenderLogs();
        }
        catch { }
    }

    private void RenderLogs()
    {
        LogsPanel.Children.Clear();
        bool onlyErr = ChkOnlyErrors.IsChecked == true;
        var items = onlyErr
            ? _logs.Where(l => l.Level.Equals("error", StringComparison.OrdinalIgnoreCase) || l.Level.Equals("warn", StringComparison.OrdinalIgnoreCase)).ToList()
            : _logs;
        if (items.Count == 0)
        {
            LogsPanel.Children.Add(new TextBlock
            {
                Text = onlyErr ? "No errors or warnings recorded today." : "No log entries yet.",
                FontSize = 11.5, Foreground = (Brush)FindResource("TextMutedBrush")
            });
            return;
        }
        foreach (var l in items.Take(20))
        {
            var dp = new DockPanel { Margin = new Thickness(0, 0, 0, 4) };
            if (l.DurationMs is not null)
            {
                var d = new TextBlock
                {
                    Text = $"{l.DurationMs}ms", FontFamily = (FontFamily)FindResource("MonoFont"), FontSize = 10,
                    Foreground = (Brush)FindResource("TextMutedBrush")
                };
                DockPanel.SetDock(d, Dock.Right);
                dp.Children.Add(d);
            }
            string lvlKey = l.Level.Equals("error", StringComparison.OrdinalIgnoreCase) ? "DangerBrush"
                : l.Level.Equals("warn", StringComparison.OrdinalIgnoreCase) ? "WarningBrush" : "TextMutedBrush";
            var lvl = new TextBlock
            {
                Text = l.Level.ToUpperInvariant(), Width = 44, FontFamily = (FontFamily)FindResource("MonoFont"),
                FontSize = 10, FontWeight = FontWeights.Bold, Foreground = (Brush)FindResource(lvlKey)
            };
            DockPanel.SetDock(lvl, Dock.Left);
            dp.Children.Add(lvl);

            string hostPart = string.IsNullOrWhiteSpace(l.Host) ? "" : $" @{l.Host}";
            string detailPart = string.IsNullOrWhiteSpace(l.Detail) ? "" : $" — {l.Detail}";
            dp.Children.Add(new TextBlock
            {
                Text = $"{l.Category}.{l.Event}{hostPart}{detailPart}",
                FontFamily = (FontFamily)FindResource("MonoFont"), FontSize = 10.5,
                Foreground = (Brush)FindResource("TextSecondaryBrush"), TextTrimming = TextTrimming.CharacterEllipsis
            });
            LogsPanel.Children.Add(dp);
        }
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

    private void OnWakeHealChanged(object sender, RoutedEventArgs e)
    {
        if (_suppress) return;
        _prefs.AutoReconnectOnWake = ChkWakeHeal.IsChecked == true;
        PreferencesChanged?.Invoke(_prefs);
    }

    private async void OnSaveNetworkClick(object sender, RoutedEventArgs e)
    {
        if (_client is null) return;
        if (!ulong.TryParse(ProbeTimeoutBox.Text, out ulong probeMs)
            || !ulong.TryParse(ConnectTimeoutBox.Text, out ulong connS)
            || !ulong.TryParse(KeepaliveIntBox.Text, out ulong kaInt)
            || !uint.TryParse(KeepaliveMaxBox.Text, out uint kaMax))
        {
            ToastRequested?.Invoke("Invalid numeric value in network policy");
            return;
        }
        try
        {
            await _client.CallRawAsync("config.network.set", new Dictionary<string, object?>
            {
                ["probe_timeout_ms"] = probeMs,
                ["connect_timeout_secs"] = connS,
                ["keepalive_interval_secs"] = kaInt,
                ["keepalive_count_max"] = kaMax
            });
            ToastRequested?.Invoke("Saved connection & network policy");
        }
        catch (Exception ex) { ToastRequested?.Invoke($"Save policy failed: {ex.Message}"); }
    }

    private async void OnResetPoolClick(object sender, RoutedEventArgs e)
    {
        if (_client is null) return;
        try
        {
            await _client.CallRawAsync("daemon.reset_pool");
            ToastRequested?.Invoke("Cleared SSH connection pool");
        }
        catch (Exception ex) { ToastRequested?.Invoke($"Reset pool failed: {ex.Message}"); }
    }

    private async void OnInstallAgentsClick(object sender, RoutedEventArgs e)
    {
        if (_client is null) return;
        BtnInstallAgents.IsEnabled = false;
        try
        {
            await _client.CallRawAsync("agent.install", new Dictionary<string, object?> { ["include_mcp"] = true });
            await RefreshAsync();
            ToastRequested?.Invoke("Installed Portico Skill & MCP into detected AI agents");
        }
        catch (Exception ex) { ToastRequested?.Invoke($"Agent install failed: {ex.Message}"); }
        finally { BtnInstallAgents.IsEnabled = true; }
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
            string? path = await _telemetry.ExportDiagnosticBundleAsync(DiagNoteBox.Text);
            DiagNoteBox.Clear();
            ToastRequested?.Invoke(string.IsNullOrWhiteSpace(path) ? "Exported diagnostic bundle" : $"Exported: {System.IO.Path.GetFileName(path)}");
        }
        catch (Exception ex) { ToastRequested?.Invoke($"Diag export failed: {ex.Message}"); }
        finally { BtnExportDiag.IsEnabled = true; }
    }

    private void OnOpenLogsFolderClick(object sender, RoutedEventArgs e)
    {
        if (_client is null) return;
        string dir = System.IO.Path.Combine(_client.DataDir, "logs");
        Directory.CreateDirectory(dir);
        try { Process.Start(new ProcessStartInfo("explorer.exe", dir) { UseShellExecute = true }); }
        catch { }
    }

    private void OnOpenVaultClick(object sender, RoutedEventArgs e) => OpenVaultRequested?.Invoke();
    private void OnLogFilterChanged(object sender, RoutedEventArgs e) => RenderLogs();
    private async void OnRefreshLogsClick(object sender, RoutedEventArgs e) => await RefreshLogsAsync();
}
