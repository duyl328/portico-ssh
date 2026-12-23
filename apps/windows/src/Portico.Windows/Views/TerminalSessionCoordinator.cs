using System.Text;
using System.Text.Json.Nodes;
using System.Windows.Controls;
using System.Windows.Threading;
using Portico.Windows.Models;
using Portico.Windows.Services;
using Portico.Windows.Themes;

namespace Portico.Windows.Views;

internal sealed class TerminalTabSession
{
    public required string Id { get; init; }
    public required string Title { get; init; }
    public required string HostId { get; init; }
    public string? WorkingDir { get; init; }
    public string? RemoteCommand { get; init; }
    public string? TmuxSession { get; set; }
    public int AutoReconnectAttempts { get; set; }
    public bool ManuallyClosed { get; set; }
    public ConPtySession? Pty { get; set; }
    public ConnectPlan? LastConnectPlan { get; set; }
    public bool IsDisconnected { get; set; }
    public int? ExitCode { get; set; }
    public StringBuilder PlainBuffer { get; } = new();
    public List<byte> RawBuffer { get; } = new();
}

/// <summary>
/// Coordinates ConPTY sessions, primary &amp; split WebView2 xterm.js bridges,
/// multi-tab state, automatic tmux reattach, quick-exec fallback, and external WT launch.
/// </summary>
internal sealed class TerminalSessionCoordinator
{
    private readonly Dispatcher _dispatcher;
    private readonly List<TerminalTabSession> _tabs = new();
    private readonly TerminalBridge _primaryBridge = new();
    private readonly List<byte> _splitRawBuffer = new();
    private readonly StringBuilder _splitPlainBuffer = new();

    private DaemonClient? _client;
    private ClientLogger? _logger;
    private TerminalBridge? _splitBridge;
    private ConPtySession? _splitPty;
    private string? _activeTabId;
    private bool _headlessFallback;
    private bool _splitOpen;
    private short _termCols = 120;
    private short _termRows = 32;

    public IReadOnlyList<TerminalTabSession> Tabs => _tabs;
    public string? ActiveTabId => _activeTabId;
    public TerminalTabSession? ActiveTab => _tabs.FirstOrDefault(t => t.Id == _activeTabId);
    public TerminalBridge PrimaryBridge => _primaryBridge;
    public bool IsHeadlessFallback => _headlessFallback;
    public bool IsSplitOpen => _splitOpen;
    public short TermCols => _termCols;
    public short TermRows => _termRows;
    public bool HasRunningSessions => _tabs.Any(t => t.Pty is { IsRunning: true }) || _splitPty is { IsRunning: true };
    public int RunningSessionCount => _tabs.Count(t => t.Pty is { IsRunning: true }) + (_splitPty is { IsRunning: true } ? 1 : 0);
    public string ExternalTerminalPreference { get; set; } = "auto";

    public event Action? StateChanged;
    public event Action? ActiveTabContentChanged;
    public event Action<string>? PrimaryFallbackAppended;
    public event Action<string>? SplitFallbackReplaced;
    public event Action<string>? SplitFallbackAppended;
    public event Action<bool>? SplitWebViewSurfaceChanged;
    public event Action<int, int>? SearchResultChanged;
    public event Action? OpenSearchRequested;
    public event Action<string>? ToastRequested;
    public event Action? SessionsListChanged;
    public event Action<bool>? NewSessionBusyChanged;
    public event Action<bool>? ReconnectBusyChanged;
    public event Action<bool>? QuickExecBusyChanged;
    public event Action? FocusQuickInputRequested;

    public TerminalSessionCoordinator(Dispatcher dispatcher)
    {
        _dispatcher = dispatcher;

        _primaryBridge.Ready += (cols, rows) => _dispatcher.Invoke(() =>
        {
            _termCols = cols;
            _termRows = rows;
            ActiveTab?.Pty?.Resize(_termCols, _termRows);
            StateChanged?.Invoke();
            ActiveTabContentChanged?.Invoke();
            _primaryBridge.Focus();
        });
        _primaryBridge.InputReceived += data => ActiveTab?.Pty?.SendInput(data);
        _primaryBridge.Resized += (cols, rows) => _dispatcher.Invoke(() =>
        {
            _termCols = cols;
            _termRows = rows;
            ActiveTab?.Pty?.Resize(_termCols, _termRows);
            StateChanged?.Invoke();
        });
        _primaryBridge.SearchResultChanged += (idx, total) => _dispatcher.Invoke(() => SearchResultChanged?.Invoke(idx, total));
        _primaryBridge.OpenSearchRequested += () => _dispatcher.Invoke(() => OpenSearchRequested?.Invoke());
        _primaryBridge.InitFailed += () => _dispatcher.Invoke(() => StateChanged?.Invoke());
    }

    public void Attach(DaemonClient client, ClientLogger? logger = null)
    {
        _client = client;
        _logger = logger ?? client.Logger;
    }

    public void SetHeadlessFallbackMode(bool headless)
    {
        _headlessFallback = headless;
        StateChanged?.Invoke();
    }

    public List<SidebarTerminalEntry> GetSidebarEntries()
        => _tabs.Select(t => new SidebarTerminalEntry(t.Id, t.Title, t.HostId)).ToList();

    public bool SelectTab(string sessionId) => ActivateTab(_tabs.FirstOrDefault(t => t.Id == sessionId));

    public bool SelectTabForHost(string hostId) => ActivateTab(_tabs.FirstOrDefault(t => t.HostId == hostId));

    public bool ActivateTab(TerminalTabSession? tab)
    {
        if (tab is null) return false;
        _activeTabId = tab.Id;
        StateChanged?.Invoke();
        ActiveTabContentChanged?.Invoke();
        return true;
    }

    public void CloseTab(string tabId)
    {
        var tab = _tabs.FirstOrDefault(t => t.Id == tabId);
        if (tab is null) return;
        tab.ManuallyClosed = true;
        _tabs.Remove(tab);
        try { tab.Pty?.Dispose(); } catch { }
        if (_activeTabId == tabId) _activeTabId = _tabs.LastOrDefault()?.Id;
        StateChanged?.Invoke();
        ActiveTabContentChanged?.Invoke();
        SessionsListChanged?.Invoke();
    }

    public void ApplyAppearance(TerminalPaletteSpec palette, double fontSize)
    {
        _primaryBridge.ApplyTheme(palette, fontSize);
        _splitBridge?.ApplyTheme(palette, fontSize);
    }

    public void FitBridges()
    {
        if (_primaryBridge.IsReady) _primaryBridge.Fit();
        if (_splitOpen && _splitBridge is { IsReady: true }) _splitBridge.Fit();
    }

    public void LoadQaFixture(HostItem host)
    {
        _headlessFallback = true;
        _tabs.Clear();
        var t1 = new TerminalTabSession { Id = "qa-1", Title = $"{host.Name} · LAN", HostId = host.Id };
        t1.PlainBuffer.AppendLine("Connected to 5090-gpu-lab via LAN (192.168.8.142:22, 14ms) · VT100 xterm.js + ConPTY");
        t1.PlainBuffer.AppendLine("Welcome to Ubuntu 26.04.1 LTS (GNU/Linux 7.0.0-14-generic x86_64)");
        t1.PlainBuffer.AppendLine("");
        t1.PlainBuffer.AppendLine("jimmy@5090-gpu-lab:~/src/portico-linux$ nvidia-smi --query-gpu=name,utilization.gpu,memory.used --format=csv");
        t1.PlainBuffer.AppendLine("NVIDIA GeForce RTX 5090, 42 %, 11240 MiB / 32607 MiB");
        t1.PlainBuffer.AppendLine("jimmy@5090-gpu-lab:~/src/portico-linux$ docker ps --format 'table {{.Names}}\\t{{.Status}}'");
        t1.PlainBuffer.AppendLine("NAMES            STATUS");
        t1.PlainBuffer.AppendLine("vllm-inference   Up 6 days");
        t1.PlainBuffer.AppendLine("caddy-proxy      Up 12 days");
        t1.PlainBuffer.Append("jimmy@5090-gpu-lab:~/src/portico-linux$ █");

        var t2 = new TerminalTabSession { Id = "qa-2", Title = "gomami-jp · Public", HostId = "h-jp" };
        t2.PlainBuffer.AppendLine("Connected to gomami-jp via Public (45.77.21.88:22, 42ms)");
        t2.PlainBuffer.Append("root@gomami-jp:/srv/gateway# █");

        _tabs.Add(t1);
        _tabs.Add(t2);
        ActivateTab(t1);
        SessionsListChanged?.Invoke();
    }

    public async Task<string?> StartSessionAsync(
        HostItem? host,
        Panel webViewHost,
        TerminalPaletteSpec initialPalette,
        string? workingDir = null,
        string? remoteCommand = null,
        string? customTitle = null)
    {
        if (_client is null || host is null) return null;

        NewSessionBusyChanged?.Invoke(true);
        try
        {
            if (!_headlessFallback)
                _ = _primaryBridge.EnsureInitializedAsync(webViewHost, initialPalette);

            var plan = await FetchConnectPlanAsync(host.Id, workingDir, remoteCommand);
            var pty = new ConPtySession(host.Id, host.Name, $"{plan.Endpoint.Label} {plan.Endpoint.RttMs}ms", _logger);
            var entry = new TerminalTabSession
            {
                Id = pty.SessionId,
                Title = string.IsNullOrWhiteSpace(customTitle) ? $"{host.Name} · {plan.Endpoint.Label}" : customTitle,
                HostId = host.Id,
                WorkingDir = workingDir,
                RemoteCommand = remoteCommand,
                TmuxSession = plan.TmuxSession,
                Pty = pty,
                LastConnectPlan = plan
            };

            StartTabPty(entry, pty, plan);
            _tabs.Add(entry);
            ActivateTab(entry);
            SessionsListChanged?.Invoke();

            if (_primaryBridge.IsReady) _primaryBridge.Focus();
            else FocusQuickInputRequested?.Invoke();
            return entry.Id;
        }
        catch (Exception ex)
        {
            _logger?.Exception("terminal", "session.start_failed", ex, host: host.Name);
            ToastRequested?.Invoke($"ConPTY 启动失败: {ex.Message}");
            return null;
        }
        finally
        {
            NewSessionBusyChanged?.Invoke(false);
        }
    }

    public async Task ReconnectActiveTabAsync()
    {
        var entry = ActiveTab;
        if (entry is null || _client is null) return;
        ReconnectBusyChanged?.Invoke(true);
        try
        {
            ConnectPlan? plan;
            try { plan = await FetchConnectPlanAsync(entry.HostId, entry.WorkingDir, entry.RemoteCommand, entry.TmuxSession); }
            catch { plan = entry.LastConnectPlan; }
            if (plan is null) { ToastRequested?.Invoke("无法获取重新连接方案"); return; }

            var oldPty = entry.Pty;
            var newPty = new ConPtySession(entry.HostId, plan.HostName, $"{plan.Endpoint.Label} {plan.Endpoint.RttMs}ms", _logger);
            entry.Pty = newPty;
            entry.LastConnectPlan = plan;
            entry.IsDisconnected = false;
            entry.ExitCode = null;
            entry.AutoReconnectAttempts = 0;
            try { oldPty?.Dispose(); } catch { }

            StartTabPty(entry, newPty, plan);
            ActivateTab(entry);
            SessionsListChanged?.Invoke();
            if (_primaryBridge.IsReady) _primaryBridge.Focus();
        }
        catch (Exception ex) { ToastRequested?.Invoke($"重新连接失败: {ex.Message}"); }
        finally { ReconnectBusyChanged?.Invoke(false); }
    }

    public async Task OpenSplitPaneAsync(
        HostItem host,
        Panel splitWebViewHost,
        TerminalPaletteSpec initialPalette,
        double fontSize,
        Func<string, Task<ConnectPlan?>>? splitConnectPlanRequested)
    {
        _splitOpen = true;
        _splitRawBuffer.Clear();
        _splitPlainBuffer.Clear();
        SplitFallbackReplaced?.Invoke($"[分屏终端] 正在连接 {host.Name}…\r\n");

        var bridge = new TerminalBridge();
        _splitBridge = bridge;
        bridge.Ready += (cols, rows) => _dispatcher.Invoke(() =>
        {
            bridge.ApplyTheme(initialPalette, fontSize);
            SplitWebViewSurfaceChanged?.Invoke(true);
            if (_splitRawBuffer.Count > 0) bridge.ResetAndWrite(_splitRawBuffer.ToArray());
            _splitPty?.Resize(cols, rows);
            bridge.Focus();
        });
        bridge.InputReceived += data => _splitPty?.SendInput(data);
        bridge.Resized += (cols, rows) => _splitPty?.Resize(cols, rows);
        bridge.OpenSearchRequested += () => _dispatcher.Invoke(() => OpenSearchRequested?.Invoke());
        bridge.InitFailed += () => _dispatcher.Invoke(() => SplitWebViewSurfaceChanged?.Invoke(false));

        if (!_headlessFallback)
            _ = bridge.EnsureInitializedAsync(splitWebViewHost, initialPalette);
        else
            SplitWebViewSurfaceChanged?.Invoke(false);

        try
        {
            ConnectPlan? plan = splitConnectPlanRequested is not null ? await splitConnectPlanRequested.Invoke(host.Id) : null;
            if (plan is null && _client is not null)
            {
                try { plan = await FetchConnectPlanAsync(host.Id, ActiveTab?.WorkingDir ?? host.Profile.WorkDir, null); }
                catch { plan = ActiveTab?.LastConnectPlan; }
            }
            plan ??= ActiveTab?.LastConnectPlan;

            if (plan is not null && _client is not null && !_headlessFallback)
            {
                var pty = new ConPtySession(host.Id, host.Name, $"Split · {plan.Endpoint.Label}", _logger);
                _splitPty = pty;
                string banner = $"\x1b[90m[Portico Split ConPTY] 正在连接 {plan.HostName} ({plan.Endpoint.Address}:{plan.Endpoint.Port}, {plan.Endpoint.RttMs}ms)…\x1b[0m\r\n";
                TerminalBridge.AppendBoundedBytes(_splitRawBuffer, Encoding.UTF8.GetBytes(banner));
                _splitPlainBuffer.Append(DisplayFormatters.StripAnsi(banner));

                WirePtyStreams(
                    pty, _splitRawBuffer, _splitPlainBuffer,
                    isCurrent: () => ReferenceEquals(_splitPty, pty),
                    isVisible: () => true,
                    writeXterm: b => { if (_splitBridge is { IsReady: true }) _splitBridge.Write(b); },
                    writeFallback: s => { if (_splitBridge is not { IsReady: true }) SplitFallbackAppended?.Invoke(s); },
                    onExited: code =>
                    {
                        string msg = $"\r\n\x1b[33m[分屏会话已退出，exit code {code}]\x1b[0m\r\n";
                        byte[] msgBytes = Encoding.UTF8.GetBytes(msg);
                        TerminalBridge.AppendBoundedBytes(_splitRawBuffer, msgBytes);
                        if (_splitBridge is { IsReady: true }) _splitBridge.Write(msgBytes);
                        else SplitFallbackAppended?.Invoke(DisplayFormatters.StripAnsi(msg));
                    });

                pty.StartSsh(plan, TerminalBridge.ResolvePorticoCliPath(), _client.DataDir, _client.PipeEndpoint, bridge.Cols, bridge.Rows);
                if (bridge.IsReady) bridge.ResetAndWrite(_splitRawBuffer.ToArray());
            }
            else
            {
                SplitFallbackReplaced?.Invoke($"[分屏终端 · {host.Name}]\r\n独立分屏已就绪。\r\n");
            }
        }
        catch (Exception ex) { ToastRequested?.Invoke($"分屏启动失败: {ex.Message}"); }
        StateChanged?.Invoke();
    }

    public void CloseSplitPane(Panel splitWebViewHost)
    {
        _splitOpen = false;
        try { _splitPty?.Dispose(); } catch { }
        _splitPty = null;
        try { _splitBridge?.Dispose(); } catch { }
        _splitBridge = null;
        _splitRawBuffer.Clear();
        _splitPlainBuffer.Clear();
        splitWebViewHost.Children.Clear();
        StateChanged?.Invoke();
    }

    public async Task SendInputOrQuickExecAsync(HostItem? host, string command)
    {
        if (ActiveTab?.Pty is { IsRunning: true } pty)
        {
            pty.SendInput(command + "\r");
            if (_primaryBridge.IsReady) _primaryBridge.Focus();
            return;
        }
        await ExecuteQuickCommandAsync(host, command);
    }

    public async Task ExecuteQuickCommandAsync(HostItem? host, string command)
    {
        if (_client is null || host is null || string.IsNullOrWhiteSpace(command)) return;
        QuickExecBusyChanged?.Invoke(true);
        PrimaryFallbackAppended?.Invoke($"\r\n$ [{host.Name}] {command}\r\n");
        try
        {
            var payload = new Dictionary<string, object?> { ["host"] = host.Id, ["command"] = command, ["raw"] = true, ["sample_secs"] = 30 };
            JsonNode? res = await _client.CallRawAsync("ai.exec", payload, TimeSpan.FromSeconds(40));
            string execStatus = res?["status"]?.GetValue<string>() ?? "ok";
            if (execStatus is "pending_approval" or "handed_over" or "rejected")
            {
                (string line, string toast) = execStatus switch
                {
                    "pending_approval" => ("[需要安全审批] 已进入 AI 安全审批队列。\r\n", "该指令需要安全审批"),
                    "handed_over" => ("[终端接管] 该指令已转交本地终端人工执行。\r\n", "该指令已转交本地终端执行"),
                    _ => ("[已拒绝] 安全审批拒绝了该指令执行。\r\n", "安全审批已拒绝该指令")
                };
                PrimaryFallbackAppended?.Invoke(line);
                ToastRequested?.Invoke(toast);
                return;
            }
            if (res?["lines"]?.AsArray() is { } lines)
                foreach (var l in lines) PrimaryFallbackAppended?.Invoke(DisplayFormatters.StripAnsi(l?.GetValue<string>() ?? "") + "\r\n");
            if (res?["exit_code"]?.GetValue<int?>() is { } rc && rc != 0)
                PrimaryFallbackAppended?.Invoke($"[exit {rc}]\r\n");
        }
        catch (Exception ex)
        {
            _logger?.Exception("terminal", "quick_exec.failed", ex, host: host.Name);
            PrimaryFallbackAppended?.Invoke($"[error] {ex.Message}\r\n");
        }
        finally
        {
            QuickExecBusyChanged?.Invoke(false);
        }
    }

    public async Task LaunchExternalTerminalAsync(HostItem? host, string? workingDir = null, string? remoteCommand = null)
    {
        if (_client is null || host is null) return;
        try
        {
            string termPref = string.IsNullOrWhiteSpace(ExternalTerminalPreference) || ExternalTerminalPreference == "auto"
                ? "windows_terminal" : ExternalTerminalPreference;
            var payload = new Dictionary<string, object?> { ["host"] = host.Id, ["terminal"] = termPref };
            if (!string.IsNullOrWhiteSpace(workingDir)) payload["working_dir"] = workingDir;
            if (!string.IsNullOrWhiteSpace(remoteCommand)) payload["remote_command"] = remoteCommand;

            JsonNode? res = await _client.CallRawAsync("host.launch_terminal", payload);
            string used = res?["terminal_used"]?.GetValue<string>() ?? "Windows Terminal";
            _logger?.Info("terminal", "external.launched", $"terminal={used}", host: host.Name);
            ToastRequested?.Invoke($"已在 {used} 打开 {host.Name}");
        }
        catch (Exception ex)
        {
            _logger?.Exception("terminal", "external.launch_failed", ex, host: host.Name);
            ToastRequested?.Invoke($"拉起外部终端失败: {ex.Message}");
        }
    }

    public void SendCtrlC() => ActiveTab?.Pty?.SendInput("\x03");

    public void ClearActiveTab()
    {
        ActiveTab?.PlainBuffer.Clear();
        ActiveTab?.RawBuffer.Clear();
        if (_primaryBridge.IsReady) _primaryBridge.Clear();
    }

    public void DisposeAll(Panel splitWebViewHost)
    {
        CloseSplitPane(splitWebViewHost);
        foreach (var t in _tabs)
        {
            t.ManuallyClosed = true;
            t.Pty?.Dispose();
        }
        _tabs.Clear();
        _primaryBridge.Dispose();
    }

    private Task<ConnectPlan> FetchConnectPlanAsync(string hostId, string? workingDir, string? remoteCommand, string? tmuxSession = null)
    {
        var payload = new Dictionary<string, object?> { ["host"] = hostId };
        if (!string.IsNullOrWhiteSpace(workingDir)) payload["working_dir"] = workingDir;
        if (!string.IsNullOrWhiteSpace(remoteCommand)) payload["remote_command"] = remoteCommand;
        if (!string.IsNullOrWhiteSpace(tmuxSession)) payload["tmux_session"] = tmuxSession;
        return _client!.CallAsync<ConnectPlan>("host.connect_plan", payload, TimeSpan.FromSeconds(20));
    }

    private void WirePtyStreams(
        ConPtySession pty, List<byte> rawBuf, StringBuilder plainBuf,
        Func<bool> isCurrent, Func<bool> isVisible,
        Action<byte[]> writeXterm, Action<string> writeFallback, Action<int> onExited)
    {
        pty.RawOutputReceived += rawBytes =>
        {
            string clean = DisplayFormatters.StripAnsi(Encoding.UTF8.GetString(rawBytes));
            _dispatcher.Invoke(() =>
            {
                if (!isCurrent()) return;
                TerminalBridge.AppendBoundedBytes(rawBuf, rawBytes);
                plainBuf.Append(clean);
                if (plainBuf.Length > 120_000) plainBuf.Remove(0, plainBuf.Length - 80_000);
                if (isVisible()) { writeXterm(rawBytes); writeFallback(clean); }
            });
        };
        pty.Exited += code => _dispatcher.Invoke(() => { if (isCurrent()) onExited(code); });
    }

    private void StartTabPty(TerminalTabSession entry, ConPtySession pty, ConnectPlan plan)
    {
        if (!string.IsNullOrWhiteSpace(plan.TmuxSession))
            entry.TmuxSession = plan.TmuxSession;

        string banner = $"\x1b[90m[Portico ConPTY] 正在连接 {plan.HostName} ({plan.Endpoint.Address}:{plan.Endpoint.Port}, {plan.Endpoint.RttMs}ms)…\x1b[0m\r\n";
        TerminalBridge.AppendBoundedBytes(entry.RawBuffer, Encoding.UTF8.GetBytes(banner));
        entry.PlainBuffer.Append(DisplayFormatters.StripAnsi(banner));

        WirePtyStreams(
            pty, entry.RawBuffer, entry.PlainBuffer,
            isCurrent: () => ReferenceEquals(entry.Pty, pty) && _tabs.Contains(entry),
            isVisible: () => _activeTabId == entry.Id,
            writeXterm: b => { if (_primaryBridge.IsReady) _primaryBridge.Write(b); },
            writeFallback: s => { if (!_primaryBridge.IsReady) PrimaryFallbackAppended?.Invoke(s); },
            onExited: code =>
            {
                entry.IsDisconnected = true;
                entry.ExitCode = code;
                bool willAutoReattach = code == 255
                    && !entry.ManuallyClosed
                    && !string.IsNullOrWhiteSpace(entry.TmuxSession)
                    && entry.AutoReconnectAttempts < 3;
                string msg = willAutoReattach
                    ? $"\r\n\x1b[33m[网络断开，正在自动重连并恢复远端 tmux 会话（第 {entry.AutoReconnectAttempts + 1}/3 次）…]\x1b[0m\r\n"
                    : $"\r\n\x1b[33m[会话已退出，exit code {code}]\x1b[0m\r\n";
                byte[] msgBytes = Encoding.UTF8.GetBytes(msg);
                TerminalBridge.AppendBoundedBytes(entry.RawBuffer, msgBytes);
                entry.PlainBuffer.Append(DisplayFormatters.StripAnsi(msg));
                if (_activeTabId == entry.Id)
                {
                    if (_primaryBridge.IsReady) _primaryBridge.Write(msgBytes);
                    else PrimaryFallbackAppended?.Invoke(DisplayFormatters.StripAnsi(msg));
                }
                StateChanged?.Invoke();
                if (willAutoReattach)
                    _ = AutoReattachTmuxTabAsync(entry);
            });

        pty.StartSsh(plan, TerminalBridge.ResolvePorticoCliPath(), _client!.DataDir, _client.PipeEndpoint, _termCols, _termRows);
    }

    private async Task AutoReattachTmuxTabAsync(TerminalTabSession entry)
    {
        if (_client is null || string.IsNullOrWhiteSpace(entry.TmuxSession)) return;
        entry.AutoReconnectAttempts++;
        int attempt = entry.AutoReconnectAttempts;
        int delaySecs = Math.Min(2 * attempt, 8);
        _logger?.Info("terminal", "tmux.auto_reattach_scheduled",
            $"session={entry.TmuxSession} attempt={attempt} delay_s={delaySecs}", host: entry.Title);
        await Task.Delay(TimeSpan.FromSeconds(delaySecs));
        if (entry.ManuallyClosed || !_tabs.Contains(entry) || !entry.IsDisconnected) return;

        try
        {
            var plan = await FetchConnectPlanAsync(entry.HostId, entry.WorkingDir, entry.RemoteCommand, entry.TmuxSession);
            if (entry.ManuallyClosed || !_tabs.Contains(entry)) return;
            var oldPty = entry.Pty;
            var newPty = new ConPtySession(entry.HostId, plan.HostName, $"{plan.Endpoint.Label} {plan.Endpoint.RttMs}ms", _logger);
            entry.Pty = newPty;
            entry.LastConnectPlan = plan;
            entry.IsDisconnected = false;
            entry.ExitCode = null;
            entry.AutoReconnectAttempts = 0;
            try { oldPty?.Dispose(); } catch { }

            StartTabPty(entry, newPty, plan);
            StateChanged?.Invoke();
            _logger?.Info("terminal", "tmux.auto_reattached", $"session={entry.TmuxSession}", host: plan.HostName);
            ToastRequested?.Invoke($"已恢复 {plan.HostName} 的远端 tmux 会话");
        }
        catch (Exception ex)
        {
            _logger?.Warn("terminal", "tmux.auto_reattach_failed", $"attempt={attempt} err={ex.Message}", host: entry.Title);
            if (!entry.ManuallyClosed && _tabs.Contains(entry) && entry.AutoReconnectAttempts < 3)
                _ = AutoReattachTmuxTabAsync(entry);
        }
    }
}
