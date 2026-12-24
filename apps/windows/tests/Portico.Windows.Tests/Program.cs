using System.IO;
using System.IO.Compression;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Portico.Windows.Controls;
using Portico.Windows.Models;
using Portico.Windows.Services;
using Portico.Windows.Themes;

int passed = 0;
int failed = 0;

void Assert(bool condition, string message)
{
    if (!condition)
        throw new Exception($"Assertion failed: {message}");
}

async Task RunTest(string name, Func<Task> body)
{
    try
    {
        await body();
        Console.WriteLine($"  [PASS] {name}");
        passed++;
    }
    catch (Exception ex)
    {
        Console.WriteLine($"  [FAIL] {name}: {ex.Message}");
        failed++;
    }
}

Console.WriteLine("Running Portico.Windows unit, DPAPI, ConPTY & Named Pipe IPC tests...");

await RunTest("FNV-1a 64-bit pipe hash matches Rust portico_core::paths::stable_path_hash", () =>
{
    const string samplePath = @"C:\Users\alice\AppData\Local\portico\portico\data";
    ulong hash = DaemonClient.ComputeStablePathHash(samplePath);
    Assert(hash == 0xb4cb36e7764c8cd0UL, $"expected 0xb4cb36e7764c8cd0, got 0x{hash:x16}");

    string pipe = DaemonClient.ResolveDefaultPipeEndpoint(samplePath);
    Assert(pipe == @"\\.\pipe\portico-daemon-b4cb36e7764c8cd0", $"unexpected pipe: {pipe}");
    Assert(DaemonClient.StripPipePrefix(pipe) == "portico-daemon-b4cb36e7764c8cd0", "StripPipePrefix mismatch");
    return Task.CompletedTask;
});

await RunTest("DisplayFormatters format bytes, speed, uptime, groups, endpoints, and sorting", () =>
{
    Assert(DisplayFormatters.FormatBytes(null) == "—", "null bytes");
    Assert(DisplayFormatters.FormatBytes(512) == "512 B", "bytes");
    Assert(DisplayFormatters.FormatBytes(1536) == "1.5 KiB", "kib");
    Assert(DisplayFormatters.FormatSpeed(2048) == "2.0 KiB/s", "speed");
    Assert(DisplayFormatters.FormatUptime(90061) == "1d 1h", "uptime days");
    Assert(DisplayFormatters.FormatUptime(3660) == "1h 1m", "uptime hours");
    Assert(DisplayFormatters.StripAnsi("\x1b[32mhello\x1b[0m") == "hello", "strip ansi");
    Assert(DisplayFormatters.OsBadge("Microsoft Windows 11 Pro") == "WIN", "os badge win");
    Assert(DisplayFormatters.OsBadge("Ubuntu 26.04 LTS") == "LNX", "os badge lnx");

    var host = new HostItem
    {
        Name = "gpu-lab", Group = "imported", Username = "dev",
        Endpoints =
        [
            new HostEndpoint { Label = "Public", Address = "1.2.3.4", Port = 2222, Priority = 1 },
            new HostEndpoint { Label = "LAN", Address = "192.168.8.10", Port = 22, Priority = 0 }
        ]
    };
    Assert(DisplayFormatters.HostDisplayGroup(host) == "Hosts", "imported group maps to Hosts");
    Assert(DisplayFormatters.PrimaryEndpointLabel(host) == "192.168.8.10", "lowest priority endpoint wins");
    Assert(DisplayFormatters.HostMatchesQuery(host, "192.168"), "endpoint address searchable");

    var sorted = DisplayFormatters.SortRemoteEntries(
    [
        new RemoteFileEntry { Name = ".env", IsDir = false },
        new RemoteFileEntry { Name = "zeta.txt", IsDir = false },
        new RemoteFileEntry { Name = "alpha", IsDir = true }
    ], showHidden: false);
    Assert(sorted.Count == 2 && sorted[0].Name == "alpha" && sorted[1].Name == "zeta.txt", "dir-first sort & dotfile filter");
    return Task.CompletedTask;
});

await RunTest("FingerprintMismatchInfo parses daemon conflict errors accurately", () =>
{
    var parsed = FingerprintMismatchInfo.Parse(
        "host fingerprint mismatch for 'mt6000': expected SHA256:AAAA, got SHA256:BBBB");
    Assert(parsed is not null, "should parse mismatch");
    Assert(parsed!.Expected == "SHA256:AAAA", $"unexpected expected: {parsed.Expected}");
    Assert(parsed.Actual == "SHA256:BBBB", $"unexpected actual: {parsed.Actual}");
    Assert(FingerprintMismatchInfo.Parse("connection timeout") is null, "non-mismatch returns null");
    return Task.CompletedTask;
});

await RunTest("UiPreferencesStore & TerminalPalettes & GlobalHotkeyService presets", () =>
{
    string tmpDir = Path.Combine(Path.GetTempPath(), $"portico-prefs-test-{Guid.NewGuid():N}");
    try
    {
        var defaults = new UiPreferences();
        Assert(!defaults.LaunchAtLogin && !defaults.SilentTrayMode && !defaults.PersistentTerminalTmux && defaults.TmuxIdleTtlMins == 480,
            "macOS parity preferences must default OFF with 480m tmux TTL");

        var saved = new UiPreferences
        {
            Appearance = "light",
            TerminalTheme = "nord",
            TerminalFontSize = 14.5,
            SidebarWidth = 290,
            FleetLayout = "list",
            GlobalHotkeyPreset = "Alt+Space",
            LaunchAtLogin = true,
            SilentTrayMode = true,
            PersistentTerminalTmux = true,
            TmuxIdleTtlMins = 1440
        };
        UiPreferencesStore.Save(tmpDir, saved);
        var loaded = UiPreferencesStore.Load(tmpDir);
        Assert(loaded.Appearance == "light", "appearance roundtrip");
        Assert(loaded.TerminalTheme == "nord", "terminal theme roundtrip");
        Assert(Math.Abs(loaded.TerminalFontSize - 14.5) < 0.01, "font size roundtrip");
        Assert(loaded.FleetLayout == "list", "fleet layout roundtrip");
        Assert(loaded.GlobalHotkeyPreset == "Alt+Space", "hotkey preset roundtrip");
        Assert(loaded.LaunchAtLogin && loaded.SilentTrayMode && loaded.PersistentTerminalTmux && loaded.TmuxIdleTtlMins == 1440,
            "macOS parity preference fields roundtrip");

        string normalCmd = WindowsAutoStartService.BuildLaunchCommand(@"C:\Program Files\Portico\Portico.exe", silentTrayMode: false);
        string silentCmd = WindowsAutoStartService.BuildLaunchCommand(@"C:\Program Files\Portico\Portico.exe", silentTrayMode: true);
        Assert(normalCmd == "\"C:\\Program Files\\Portico\\Portico.exe\"", $"unexpected normal auto-start cmd: {normalCmd}");
        Assert(silentCmd == "\"C:\\Program Files\\Portico\\Portico.exe\" --background", $"unexpected silent auto-start cmd: {silentCmd}");

        if (OperatingSystem.IsWindows())
        {
            string testSubKey = $@"Software\PorticoTests\AutoStart_{Guid.NewGuid():N}";
            try
            {
                var enableRes = WindowsAutoStartService.Apply(true, true, @"C:\Portico\Portico.exe", testSubKey, "PorticoTest");
                Assert(enableRes.Success, $"HKCU auto-start apply failed: {enableRes.ErrorMessage}");
                var stateOn = WindowsAutoStartService.Query(testSubKey, "PorticoTest");
                Assert(stateOn.Enabled && stateOn.SilentBackground, "HKCU query must report Enabled + SilentBackground");

                var disableRes = WindowsAutoStartService.Apply(false, false, null, testSubKey, "PorticoTest");
                Assert(disableRes.Success, $"HKCU auto-start disable failed: {disableRes.ErrorMessage}");
                var stateOff = WindowsAutoStartService.Query(testSubKey, "PorticoTest");
                Assert(!stateOff.Enabled, "HKCU query must report Enabled=false after removal");
            }
            finally
            {
                try { Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(testSubKey, throwOnMissingSubKey: false); } catch { }
            }
        }

        Assert(TerminalPalettes.All.Count == 6, "6 curated terminal palettes");
        Assert(TerminalPalettes.IsFollowTheme("auto") && TerminalPalettes.IsFollowTheme("follow_theme") && !TerminalPalettes.IsFollowTheme("obsidian"), "Follow Theme detection");
        Assert(TerminalPalettes.Resolve("auto", AppThemeMode.Light).Id == "paper_light", "auto light -> paper_light");
        Assert(TerminalPalettes.Resolve("auto", AppThemeMode.Dark).Id == "obsidian", "auto dark -> obsidian");
        Assert(TerminalPalettes.ResolveChrome("auto", AppThemeMode.Light).IsLight, "auto light resolves light chrome");
        Assert(!TerminalPalettes.ResolveChrome("auto", AppThemeMode.Dark).IsLight, "auto dark resolves dark chrome");
        Assert(!TerminalPalettes.ResolveChrome("obsidian", AppThemeMode.Light).IsLight, "obsidian stays dark chrome in light app mode");

        var (mods, vk) = GlobalHotkeyService.ParsePreset("Alt+Space");
        Assert(mods == 0x0001 && vk == 0x20, "Alt+Space hotkey parse");
        Assert(ConPtySession.IsConPtyAvailable(), "Windows ConPTY CreatePseudoConsole should be available");
    }
    finally
    {
        if (Directory.Exists(tmpDir))
            Directory.Delete(tmpDir, recursive: true);
    }
    return Task.CompletedTask;
});

await RunTest("WindowsKeyStore DPAPI CurrentUser encrypt/decrypt roundtrip", () =>
{
    string tmpDir = Path.Combine(Path.GetTempPath(), $"portico-dpapi-test-{Guid.NewGuid():N}");
    try
    {
        var ks = new WindowsKeyStore(tmpDir);
        Assert(!ks.GetStatus().HasKey, "initial status should have no key");
        var (key1, backend1) = ks.LoadOrCreateKey();
        Assert(backend1 == "windows_dpapi", "backend should be windows_dpapi");
        Assert(key1.Length >= 32, "key length");

        string? loaded = ks.LoadKey();
        Assert(loaded == key1, "loaded DPAPI key must match created key");
        Assert(ks.GetStatus().HasKey, "status should report HasKey=true");

        string rawDisk = File.ReadAllText(ks.KeyFilePath, Encoding.Latin1);
        Assert(!rawDisk.Contains(key1), "DPAPI file must not store plaintext");
    }
    finally
    {
        if (Directory.Exists(tmpDir))
            Directory.Delete(tmpDir, recursive: true);
    }
    return Task.CompletedTask;
});

await RunTest("DaemonClient JSON-RPC over real Windows NamedPipeServerStream", async () =>
{
    string pipeName = $"portico-unit-test-{Guid.NewGuid():N}";
    string fullPipe = $@"\\.\pipe\{pipeName}";

    using var server = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 2, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
    var serverTask = Task.Run(async () =>
    {
        await server.WaitForConnectionAsync();
        using var reader = new StreamReader(server, new UTF8Encoding(false), false, 4096, leaveOpen: true);
        using var writer = new StreamWriter(server, new UTF8Encoding(false), 4096, leaveOpen: true) { AutoFlush = true };
        string? reqLine = await reader.ReadLineAsync();
        var req = JsonNode.Parse(reqLine!);
        long id = req!["id"]!.GetValue<long>();
        string method = req["method"]!.GetValue<string>();
        Assert(method == "daemon.status", $"unexpected method: {method}");
        string resp = JsonSerializer.Serialize(new
        {
            id,
            result = new
            {
                version = "0.1.0",
                protocol_version = "0.1",
                pid = 4242,
                socket_path = fullPipe,
                data_dir = @"C:\tmp",
                host_count = 3,
                vault_initialized = true,
                vault_unlocked = true
            }
        });
        await writer.WriteLineAsync(resp);
    });

    var client = new DaemonClient(Path.GetTempPath(), fullPipe, TimeSpan.FromSeconds(5));
    var status = await client.CallAsync<DaemonStatus>("daemon.status");
    await serverTask;

    Assert(status.Version == "0.1.0", "version mismatch");
    Assert(status.Pid == 4242, "pid mismatch");
    Assert(status.HostCount == 3, "host_count mismatch");
    Assert(status.VaultUnlocked, "vault_unlocked mismatch");
});

await RunTest("macOS parity: HostKeyAlias SSH command, network speed, auth guidance & Rust snapshot JSON", () =>
{
    Assert(DisplayFormatters.FormatNetworkSpeed(null) == "—", "null net speed");
    Assert(DisplayFormatters.FormatNetworkSpeed(512) == "512 B/s", "B/s");
    Assert(DisplayFormatters.FormatNetworkSpeed(2048) == "2.0 KB/s", "KB/s");
    Assert(DisplayFormatters.FormatNetworkSpeed(3 * 1024 * 1024) == "3.0 MB/s", "MB/s");

    var homeRouter = new HostItem
    {
        Id = "id-home", Name = "mt6000-home", Username = "root",
        Endpoints = [new HostEndpoint { Label = "LAN", Address = "192.168.8.1", Port = 22, Priority = 0 }]
    };
    var officeRouter = new HostItem
    {
        Id = "id-office", Name = "mt6000-office", Username = "root",
        Endpoints = [new HostEndpoint { Label = "LAN", Address = "192.168.8.1", Port = 22, Priority = 0 }]
    };
    var uniqueBox = new HostItem
    {
        Id = "id-unique", Name = "solo", Username = "dev",
        Endpoints = [new HostEndpoint { Label = "LAN", Address = "10.0.0.9", Port = 2222, Priority = 0 }]
    };

    string sharedCmd = DisplayFormatters.FormatSshCommand(officeRouter, null, [homeRouter, officeRouter, uniqueBox]);
    Assert(sharedCmd == "ssh -o HostKeyAlias=portico-id-office -o CheckHostIP=no root@192.168.8.1",
        $"unexpected shared-IP ssh cmd: {sharedCmd}");

    string soloCmd = DisplayFormatters.FormatSshCommand(uniqueBox, null, [homeRouter, officeRouter, uniqueBox]);
    Assert(soloCmd == "ssh -p 2222 dev@10.0.0.9", $"unexpected solo ssh cmd: {soloCmd}");

    Assert(DisplayFormatters.FormatAuthGuidanceSummary(new AuthFailureGuidance { VaultLocked = true })
        .Contains("解锁密钥库"), "vault locked guidance");
    Assert(DisplayFormatters.FormatAuthGuidanceSummary(new AuthFailureGuidance
        {
            TriedSources = ["已绑定凭证（~/.ssh/id_mt6000）"]
        }).StartsWith("已绑定凭证（~/.ssh/id_mt6000）未匹配"), "explicit bound guidance");

    const string rustSnapJson = """
    {
      "host_id": "h1",
      "reachable": true,
      "system_info": { "os_name": "Ubuntu 24.04", "cpu_cores": 16, "uptime_secs": 3600 },
      "cpu_percent": 12.5,
      "memory": { "used_bytes": 4096, "total_bytes": 8192 },
      "disks": [{ "mount_point": "/", "used_bytes": 500, "total_bytes": 1000 }],
      "gpus": [{ "name": "RTX 5090", "utilization_percent": 30, "temperature_celsius": 55 }],
      "network": { "rx_bytes_per_sec": 1048576.0, "tx_bytes_per_sec": 2048.0, "rx_bytes_total": 9000, "tx_bytes_total": 4000 },
      "auth_guidance": { "vault_locked": false, "tried_sources": ["已绑定凭证（key1）"], "summary": "need pwd" }
    }
    """;
    var decoded = JsonSerializer.Deserialize<HostSnapshot>(rustSnapJson, PorticoJson.Options)!;
    Assert(decoded.System?.OsName == "Ubuntu 24.04" && decoded.System.CpuCores == 16, "system_info decode");
    Assert(Math.Abs(decoded.Memory!.Percent - 50.0) < 0.01, "computed memory percent");
    Assert(decoded.Disks.Count == 1 && decoded.Disks[0].Mount == "/" && Math.Abs(decoded.Disks[0].Percent - 50.0) < 0.01, "disk mount_point + percent");
    Assert(decoded.Gpus.Count == 1 && decoded.Gpus[0].TemperatureC == 55, "gpu temperature_celsius");
    Assert(decoded.Network is not null && decoded.Network.RxBytesTotal == 9000, "network throughput decode");
    Assert(decoded.AuthGuidance is not null && decoded.AuthGuidance.TriedSources.Count == 1, "auth_guidance decode");
    return Task.CompletedTask;
});

await RunTest("Multi-monitor PerMonitorV2 text formatting & device-pixel scroll snapping", () =>
{
    Assert(ThemeManager.DefaultBackdrop == Wpf.Ui.Controls.WindowBackdropType.Tabbed, "DefaultBackdrop must be Mica Alt (Tabbed)");
    Assert(ThemeManager.NormalizePreferenceMode("LIGHT") == "light", "normalize light");
    Assert(ThemeManager.NormalizePreferenceMode("Dark") == "dark", "normalize dark");
    Assert(ThemeManager.NormalizePreferenceMode("unknown") == "system", "normalize fallback to system");
    Assert(ThemeManager.ResolveEffectiveTheme("light", () => AppThemeMode.Dark) == AppThemeMode.Light, "explicit light overrides system");
    Assert(ThemeManager.ResolveEffectiveTheme("dark", () => AppThemeMode.Light) == AppThemeMode.Dark, "explicit dark overrides system");
    Assert(ThemeManager.ResolveEffectiveTheme("system", () => AppThemeMode.Dark) == AppThemeMode.Dark, "system resolves dark");
    Assert(ThemeManager.ResolveEffectiveTheme("system", () => AppThemeMode.Light) == AppThemeMode.Light, "system resolves light");

    Assert(ThemeManager.ResolveTextFormattingMode(1.0) == System.Windows.Media.TextFormattingMode.Ideal, "100% scale uses Ideal DirectWrite shaping");
    Assert(ThemeManager.ResolveTextFormattingMode(1.25) == System.Windows.Media.TextFormattingMode.Ideal, "125% scale uses Ideal DirectWrite shaping");
    Assert(ThemeManager.ResolveTextFormattingMode(1.5) == System.Windows.Media.TextFormattingMode.Ideal, "150% scale uses Ideal DirectWrite shaping");
    Assert(ThemeManager.ResolveTextFormattingMode(1.75) == System.Windows.Media.TextFormattingMode.Ideal, "175% scale uses Ideal DirectWrite shaping");

    double snapped125 = SmoothScrollBehavior.SnapOffsetToDevicePixels(100.37, 1.25);
    Assert(Math.Abs(snapped125 * 1.25 - Math.Round(snapped125 * 1.25)) < 1e-6, $"125% scroll offset not snapped: {snapped125}");
    double snapped150 = SmoothScrollBehavior.SnapOffsetToDevicePixels(42.22, 1.5);
    Assert(Math.Abs(snapped150 * 1.5 - Math.Round(snapped150 * 1.5)) < 1e-6, $"150% scroll offset not snapped: {snapped150}");
    return Task.CompletedTask;
});

await RunTest("TerminalBridge xterm.js framing, bounded VT buffer & ANSI theme payloads", () =>
{
    byte[] sample = Encoding.UTF8.GetBytes("\x1b[32mhello 世界\x1b[0m\r\n");
    string writeJson = TerminalBridge.BuildWriteMessage(sample);
    var writeNode = JsonNode.Parse(writeJson)!;
    Assert(writeNode["type"]!.GetValue<string>() == "write", "write message type");
    byte[] roundtrip = Convert.FromBase64String(writeNode["data"]!.GetValue<string>());
    Assert(roundtrip.SequenceEqual(sample), "base64 VT payload exact roundtrip");

    var rawBuf = new List<byte>();
    TerminalBridge.AppendBoundedBytes(rawBuf, new byte[60], maxBytes: 100, keepBytes: 60);
    TerminalBridge.AppendBoundedBytes(rawBuf, new byte[60], maxBytes: 100, keepBytes: 60);
    Assert(rawBuf.Count == 60, $"bounded buffer should trim to 60 bytes, got {rawBuf.Count}");

    var darkPal = TerminalPalettes.Resolve("obsidian", AppThemeMode.Dark);
    var darkThemeNode = JsonNode.Parse(TerminalBridge.BuildThemeMessage(darkPal, 13.0))!;
    Assert(darkThemeNode["type"]!.GetValue<string>() == "theme", "theme msg type");
    Assert(darkThemeNode["theme"]!["background"]!.GetValue<string>() == "#15171C", "obsidian bg");
    Assert(darkThemeNode["theme"]!["green"]!.GetValue<string>() == "#34D399", "dark ansi green");

    var lightPal = TerminalPalettes.Resolve("paper_light", AppThemeMode.Light);
    var lightThemeNode = JsonNode.Parse(TerminalBridge.BuildThemeMessage(lightPal, 12.0))!;
    Assert(lightThemeNode["theme"]!["background"]!.GetValue<string>() == "#F8F9FB", "paper light bg");
    return Task.CompletedTask;
});

await RunTest("Real Rust daemon JSON schema parity: RemoteFileEntry, TransferJob, ContainerInspectInfo, SftpDirSize", () =>
{
    const string fileJson = """
    {
      "name": "model.safetensors",
      "path": "/data/model.safetensors",
      "is_dir": false,
      "is_symlink": true,
      "symlink_target": "/mnt/nvme/model.safetensors",
      "permissions": "lrwxrwxrwx",
      "mode": 41471,
      "size_bytes": 1048576,
      "modified_at": "2026-12-21T10:00:00Z",
      "owner": "jimmy",
      "group": "users"
    }
    """;
    var entry = JsonSerializer.Deserialize<RemoteFileEntry>(fileJson, PorticoJson.Options)!;
    Assert(entry.Size == 1048576, $"expected size_bytes 1048576, got {entry.Size}");
    Assert(entry.SymlinkTarget == "/mnt/nvme/model.safetensors", "symlink_target decode");
    Assert(entry.Owner == "jimmy" && entry.Group == "users", "owner/group decode");

    const string transferJson = """
    {
      "id": "t-1",
      "file_name": "weights.tar.gz",
      "source_label": "5090-gpu-lab",
      "target_label": "gomami-jp",
      "status": { "state": "failed", "message": "connection reset" },
      "total_bytes": 2000,
      "completed_bytes": 500,
      "speed_bytes_per_sec": 12345.0
    }
    """;
    var job = JsonSerializer.Deserialize<TransferJob>(transferJson, PorticoJson.Options)!;
    Assert(job.Status == "failed", $"expected failed status, got {job.Status}");
    Assert(job.EffectiveError == "connection reset", "failed message decode");
    Assert(job.EffectiveBytesTransferred == 500, "completed_bytes decode");
    Assert(Math.Abs((job.EffectiveSpeedBps ?? 0) - 12345.0) < 0.01, "speed_bytes_per_sec decode");
    Assert(job.EffectiveLabel.Contains("weights.tar.gz") && job.EffectiveLabel.Contains("5090-gpu-lab"), "effective label");

    const string inspectJson = """
    {
      "container_id": "c1",
      "image": "vllm/vllm-openai:latest",
      "restart_policy": "unless-stopped",
      "gpu_memory_mb": 11240,
      "port_bindings": [{ "host_ip": "127.0.0.1", "host_port": 8000, "container_port": "8000/tcp" }],
      "mounts": [{ "mount_type": "bind", "source": "/data", "destination": "/models", "read_write": false }],
      "network_endpoints": [{ "network": "bridge", "ip_address": "172.17.0.2", "gateway": "172.17.0.1" }]
    }
    """;
    var inspect = JsonSerializer.Deserialize<ContainerInspectInfoModel>(inspectJson, PorticoJson.Options)!;
    Assert(inspect.GpuMemoryMb == 11240, "gpu_memory_mb decode");
    Assert(inspect.PortBindings.Count == 1 && inspect.PortBindings[0].HostPort == 8000, "port_bindings decode");
    Assert(inspect.Mounts.Count == 1 && !inspect.Mounts[0].ReadWrite, "mounts decode");
    Assert(inspect.NetworkEndpoints.Count == 1 && inspect.NetworkEndpoints[0].IpAddress == "172.17.0.2", "network_endpoints decode");

    const string dirSizeJson = """{"host_id":"h1","path":"/srv","total_bytes":40960,"file_count":12}""";
    var ds = JsonSerializer.Deserialize<SftpDirSizeResultModel>(dirSizeJson, PorticoJson.Options)!;
    Assert(ds.TotalBytes == 40960 && ds.FileCount == 12, "dir_size decode");

    const string tunnelJson = """{"id":"tun-1","host":"5090","local_port":8080,"remote_host":"127.0.0.1","remote_port":8000,"ttl_secs":3600}""";
    var tun = JsonSerializer.Deserialize<TunnelInfo>(tunnelJson, PorticoJson.Options)!;
    Assert(tun.HostName == "5090", $"TunnelInfo should decode 'host' field, got '{tun.HostName}'");

    const string aiEventJson = """{"id":"e1","timestamp":"2026-12-21T08:00:00Z","session_id":"ai_1122aabb","source":"codex-cli","agent_kind":"codex","session_label":"portico-ssh","task":"更新系统软件包","action":"ai.exec","command":"sudo apt update","host":"5090","risk":"high_risk","status":"handed_over","duration_ms":42,"result_summary":"handed over","result_preview":"opened terminal","output_ref":"out-1"}""";
    var ev = JsonSerializer.Deserialize<AiActivityEvent>(aiEventJson, PorticoJson.Options)!;
    Assert(ev.Status == "handed_over" && ev.ResultPreview == "opened terminal" && ev.OutputRef == "out-1", "AiActivityEvent handed_over + preview decode");
    Assert(ev.ResolvedAgentKind == "codex" && ev.AgentDisplayName == "Codex" && ev.ResolvedSessionTag == "portico-ssh" && ev.Task == "更新系统软件包", "AiActivityEvent attribution decode");
    return Task.CompletedTask;
});

await RunTest("P0 protocol payloads & handed_over status localization regression lock", () =>
{
    Assert(DisplayFormatters.FormatApprovalStateLabel("handed_over") == "终端接管", "handed_over approval label");
    Assert(DisplayFormatters.FormatAiStatusLabel("handed_over") == "终端接管", "handed_over status label");
    Assert(DisplayFormatters.ResolveAiStatusTone("handed_over") == "handover", "handed_over tone");
    Assert(DisplayFormatters.FormatRiskLabel("high_risk") == "L3 高危", "high_risk label");

    var atomicPayload = Portico.Windows.Views.CommandsView.BuildAtomicRunPayload("h1", "gpu-check", new Dictionary<string, string> { ["n"] = "1" });
    Assert(atomicPayload.ContainsKey("command") && !atomicPayload.ContainsKey("name") && (string?)atomicPayload["command"] == "gpu-check",
        "ai.run_atomic must send 'command' instead of 'name'");

    var pbPayload = Portico.Windows.Views.CommandsView.BuildPlaybookPayload("daily", "desc", ["cmd-1", "cmd-2"], "pb-1");
    Assert(pbPayload["steps"] is List<string> stepList && stepList.SequenceEqual(["cmd-1", "cmd-2"]),
        "cmd.playbook_add/update must send Vec<String> steps");

    var agentPayload = Portico.Windows.Views.AiCenterView.BuildAgentInstallPayload(["codex"], includeMcp: true);
    Assert(agentPayload.ContainsKey("targets") && agentPayload.ContainsKey("include_mcp") && !agentPayload.ContainsKey("agents"),
        "agent.install must send 'targets' and 'include_mcp'");
    return Task.CompletedTask;
});

await RunTest("Daemon hot-restart safety guard protects active async jobs and transfers", () =>
{
    var oldProc = new DateTime(2026, 12, 21, 10, 0, 0, DateTimeKind.Utc);
    var newerBin = oldProc.AddSeconds(10);

    var busyStatus = new DaemonStatus
    {
        ActiveAsyncJobs = 1,
        Capabilities = ["ai_async_exec", "sftp_pipelined"]
    };
    Assert(!DaemonClient.ShouldRestartDaemon(busyStatus, newerBin, oldProc),
        "must NOT restart daemon when active async jobs are running");

    var idleStatus = new DaemonStatus
    {
        ActiveAsyncJobs = 0,
        ActiveTransfers = 0,
        Capabilities = ["ai_async_exec", "sftp_pipelined"]
    };
    Assert(DaemonClient.ShouldRestartDaemon(idleStatus, newerBin, oldProc),
        "should restart idle daemon when newer binary is available");
    Assert(!DaemonClient.ShouldRestartDaemon(idleStatus, oldProc.AddSeconds(1), oldProc),
        "should NOT restart when binary mtime delta <= 2s");

    var outdatedCaps = new DaemonStatus
    {
        ActiveAsyncJobs = 2,
        Capabilities = ["legacy_only"]
    };
    Assert(DaemonClient.ShouldRestartDaemon(outdatedCaps, oldProc, oldProc),
        "must restart when required capabilities are missing");
    return Task.CompletedTask;
});

await RunTest("HostMergeHelper detects same-fingerprint & suffix-sibling hosts and available local ports", () =>
{
    var h1 = new HostItem { Id = "h1", Name = "lab-gpu", Username = "dev", Fingerprint = "SHA256:XYZ", Endpoints = [new HostEndpoint { Label = "LAN", Address = "192.168.1.10" }] };
    var h2 = new HostItem { Id = "h2", Name = "lab-gpu-tailscale", Username = "dev", Fingerprint = "SHA256:XYZ", Endpoints = [new HostEndpoint { Label = "TS", Address = "100.64.0.5" }] };
    var h3 = new HostItem { Id = "h3", Name = "office-nas-lan", Username = "root", Endpoints = [new HostEndpoint { Label = "LAN", Address = "10.0.0.2" }] };
    var h4 = new HostItem { Id = "h4", Name = "office-nas-vpn", Username = "root", Endpoints = [new HostEndpoint { Label = "VPN", Address = "10.8.0.2" }] };

    var suggestions = HostMergeHelper.DetectMergeSuggestions([h1, h2, h3, h4]);
    Assert(suggestions.Count == 2, $"expected 2 merge suggestions, got {suggestions.Count}");
    Assert(suggestions[0].Primary.Id == "h1" && suggestions[0].Secondary.Id == "h2", "fingerprint merge suggestion");
    Assert(suggestions[1].Reason.Contains("office-nas"), "suffix sibling merge suggestion");

    int suggested = HostMergeHelper.SuggestAvailableLocalPort(54321);
    Assert(suggested is >= 1 and <= 65535 && HostMergeHelper.IsLocalPortAvailable(suggested), "suggested local port should be bindable");
    return Task.CompletedTask;
});

await RunTest("ChmodDialog rwx bitmask parsing & Docker exec/logs shell quoting", () =>
{
    uint bits644 = Portico.Windows.Dialogs.ChmodDialog.ParsePermissions("-rw-r--r--");
    Assert(bits644 == 0b110_100_100, $"expected 0644, got {Convert.ToString(bits644, 8)}");
    Assert(Portico.Windows.Dialogs.ChmodDialog.FormatSymbolic(0b111_101_101) == "rwxr-xr-x", "0755 symbolic");

    string execCmd = Portico.Windows.Views.ContainersView.BuildDockerExecCommand("vllm-api");
    Assert(execCmd.Contains("docker exec -it 'vllm-api'") && execCmd.Contains("exec bash || exec sh"), "docker exec cmd");

    string logsCmd = Portico.Windows.Views.ContainersView.BuildDockerLogsCommand("app's-pod");
    Assert(logsCmd.Contains("docker logs --tail 100 -f 'app'\\''s-pod'"), $"unsafe logs quoting: {logsCmd}");
    return Task.CompletedTask;
});

await RunTest("HostServicesReport decodes Rust JSON and filters starting/active/autostart services", () =>
{
    const string json = """
    {
      "host_id": "h1",
      "host_name": "gpu-5090",
      "managers": ["systemd", "cron"],
      "platform": "linux",
      "summary": { "total": 4, "running": 2, "starting": 1, "failed": 0, "stopped": 1, "auto_start_enabled": 3, "auto_start_inactive": 1 },
      "services": [
        { "name": "ai-worker.service", "manager": "systemd", "scope": "system", "state": "starting", "auto_start": true, "auto_start_state": "enabled", "is_system": false },
        { "name": "nginx.service", "manager": "systemd", "scope": "system", "state": "running", "auto_start": true, "auto_start_state": "enabled", "is_system": false },
        { "name": "systemd-journald.service", "manager": "systemd", "scope": "system", "state": "running", "auto_start": false, "auto_start_state": "static", "is_system": true },
        { "name": "caddy.service", "manager": "systemd", "scope": "system", "state": "stopped", "auto_start": true, "auto_start_state": "enabled", "is_system": false }
      ],
      "warnings": [],
      "sampled_at": "2026-12-21T08:00:00Z"
    }
    """;
    var report = JsonSerializer.Deserialize<HostServicesReport>(json, PorticoJson.Options)!;
    Assert(report.Summary.Starting == 1 && report.Summary.AutoStartEnabled == 3, "summary decode");
    var active = report.Filter("active", includeSystem: false);
    Assert(active.Count == 2 && active[0].Name == "ai-worker.service", "active filter hides system");
    var autostart = report.Filter("autostart", includeSystem: false);
    Assert(autostart.Count == 3 && autostart[2].IsAutoStartInactive, "autostart filter + inactive flag");
    return Task.CompletedTask;
});

await RunTest("ClientLogger.Sanitize scrubs PEM keys, passwords, tokens, OTP, SSH keys and keeps UTF-8", () =>
{
    string pemInput = "before\n-----BEGIN OPENSSH PRIVATE KEY-----\nb3BlbnNzaC1rZXktdjEAAAAABG5vbmU=\n-----END OPENSSH PRIVATE KEY-----\nafter";
    string pemOut = ClientLogger.Sanitize(pemInput);
    Assert(!pemOut.Contains("b3BlbnNzaC1rZXktdjE"), "PEM private key body must be redacted");
    Assert(pemOut.Contains("[REDACTED_PRIVATE_KEY]") && pemOut.Contains("before") && pemOut.Contains("after"), "PEM placeholder & surrounding context");

    string secretsInput =
        "中文诊断日志：password=MyS3cret! passwd='abc' sudo_password=rootpwd123 "
        + "{\"passphrase\":\"vault-pass-99\",\"api_key\":\"sk-live-987654321\",\"otp\":123456,\"totp\":\"654321\"} "
        + "Authorization: Bearer eyJhbGciOiJIUzI1NiJ9.payload.sig "
        + "key=ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIOMqqnkVzrm0SdG6UOoqKLsabgH5C9okWi0dh2l9GKJl user@box";
    string clean = ClientLogger.Sanitize(secretsInput);
    Assert(clean.Contains("中文诊断日志"), "Chinese UTF-8 must be preserved");
    Assert(!clean.Contains("MyS3cret!"), "password must be scrubbed");
    Assert(!clean.Contains("rootpwd123"), "sudo_password must be scrubbed");
    Assert(!clean.Contains("vault-pass-99"), "JSON passphrase must be scrubbed");
    Assert(!clean.Contains("sk-live-987654321"), "JSON api_key must be scrubbed");
    Assert(!clean.Contains("123456"), "JSON numeric otp must be scrubbed");
    Assert(!clean.Contains("654321"), "JSON totp must be scrubbed");
    Assert(!clean.Contains("eyJhbGciOiJIUzI1NiJ9"), "Bearer token must be scrubbed");
    Assert(!clean.Contains("AAAAC3NzaC1lZDI1NTE5"), "ssh-ed25519 key blob must be scrubbed");

    string truncated = ClientLogger.Sanitize(new string('A', 200), maxLen: 40);
    Assert(truncated.Length == 40 && truncated.EndsWith("..."), $"expected 40-char truncated string, got {truncated.Length}");
    return Task.CompletedTask;
});

await RunTest("ClientLogger JSONL rolling write, readback, pruning, crash log & ExportOfflineZipFallback", () =>
{
    string tmpDir = Path.Combine(Path.GetTempPath(), $"portico-logger-test-{Guid.NewGuid():N}");
    try
    {
        string logsDir = Path.Combine(tmpDir, "logs");
        Directory.CreateDirectory(logsDir);
        string expiredLog = Path.Combine(logsDir, "windows-gui-2020-01-01.jsonl");
        File.WriteAllText(expiredLog, "{\"ts\":\"2020-01-01T00:00:00Z\",\"level\":\"info\",\"category\":\"ui\",\"event\":\"old\"}\n");

        var logger = new ClientLogger(tmpDir, @"\\.\pipe\portico-test");
        Assert(!File.Exists(expiredLog), "14-day retention must prune expired windows-gui log on init");

        logger.Info("lifecycle", "startup", "中文启动完成", host: "win11-dev");
        logger.Warn("ipc", "rpc.slow", "method=host.probe_all password=LeakCheck1", durationMs: 1450);
        logger.Exception("sftp", "upload.failed", new InvalidOperationException("token=SecretTok999 failed"), host: "5090-gpu-lab");

        var entries = logger.ReadRecentLocalLogs(50);
        Assert(entries.Count == 3, $"expected 3 local JSONL entries, got {entries.Count}");
        Assert(entries.All(e => e.Source == "windows-wpf"), "all local entries must carry source=windows-wpf");
        Assert(entries.Any(e => e.Category == "lifecycle" && e.Detail == "中文启动完成"), "Chinese UTF-8 JSONL roundtrip");
        Assert(entries.All(e => !(e.Detail?.Contains("LeakCheck1") ?? false)), "JSONL must not persist password");
        Assert(entries.All(e => !(e.Detail?.Contains("SecretTok999") ?? false)), "JSONL must not persist token");
        Assert(entries.Any(e => e.Category == "sftp" && e.ErrorCode == nameof(InvalidOperationException)), "Exception error_code recorded");

        // Seed daemon log & crash log with sensitive content to verify offline ZIP scrubbing
        string daemonLog = Path.Combine(logsDir, $"porticod-{DateTime.UtcNow:yyyy-MM-dd}.jsonl");
        File.WriteAllText(daemonLog,
            "{\"ts\":\"2026-12-23T06:00:00Z\",\"level\":\"error\",\"category\":\"ssh\",\"event\":\"auth_fail\",\"detail\":\"sudo_password=UltraSecret99\"}\n");
        logger.AppendCrashReport(new Exception("crash with passphrase=VaultCrashPwd"), "TaskScheduler.UnobservedTaskException");

        string crashFile = Path.Combine(logsDir, "windows-gui-crashes.log");
        Assert(File.Exists(crashFile), "windows-gui-crashes.log must exist");
        string crashText = File.ReadAllText(crashFile);
        Assert(crashText.Contains("TaskScheduler.UnobservedTaskException") && !crashText.Contains("VaultCrashPwd"),
            "crash log must record origin and scrub secrets");

        var zipRes = logger.ExportOfflineZipFallback("用户反馈 Bearer SuperSecretBearerToken");
        Assert(zipRes.IsOfflineFallback && zipRes.Format == "zip", "offline fallback metadata");
        Assert(File.Exists(zipRes.OutputPath) && zipRes.BytesWritten > 0, "offline ZIP file created");
        Assert((zipRes.FilesIncluded ?? 0) >= 4, $"expected >=4 files in ZIP, got {zipRes.FilesIncluded}");

        using var archive = ZipFile.OpenRead(zipRes.OutputPath);
        var names = archive.Entries.Select(e => e.FullName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert(names.Contains("client_env.json"), "ZIP must contain client_env.json");
        Assert(names.Contains("user_note.txt"), "ZIP must contain user_note.txt");
        Assert(names.Any(n => n.StartsWith("logs/windows-gui-", StringComparison.OrdinalIgnoreCase) && n.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase)),
            "ZIP must contain windows-gui JSONL");
        Assert(names.Contains("logs/windows-gui-crashes.log"), "ZIP must contain windows-gui-crashes.log");
        Assert(names.Any(n => n.StartsWith("logs/porticod-", StringComparison.OrdinalIgnoreCase)), "ZIP must contain porticod JSONL");

        foreach (var entry in archive.Entries)
        {
            using var sr = new StreamReader(entry.Open(), Encoding.UTF8);
            string body = sr.ReadToEnd();
            Assert(!body.Contains("UltraSecret99"), $"secret leaked in {entry.FullName}");
            Assert(!body.Contains("SuperSecretBearerToken"), $"bearer leaked in {entry.FullName}");
            Assert(!body.Contains("VaultCrashPwd"), $"crash secret leaked in {entry.FullName}");
            Assert(!body.Contains("LeakCheck1"), $"password leaked in {entry.FullName}");
            if (entry.FullName == "user_note.txt")
                Assert(body.Contains("用户反馈"), "user_note.txt must preserve Chinese note");
        }
    }
    finally
    {
        if (Directory.Exists(tmpDir))
            Directory.Delete(tmpDir, recursive: true);
    }
    return Task.CompletedTask;
});

await RunTest("v3 SecurityPolicy, BastionShell validator, JIT, KBI & ServiceInspect/Action JSON parity", () =>
{
    Assert(HostTierHelper.Normalize("PRODUCTION") == "prod", "tier normalize");
    Assert(HostTierHelper.ShortBadge("read_only") == "RO", "tier short badge");
    Assert(HostSecurityValidator.ValidateCountdownSeconds(10) is null, "valid countdown 10s");
    Assert(HostSecurityValidator.ValidateCountdownSeconds(0) is not null, "invalid countdown 0s");
    Assert(HostSecurityValidator.ValidateCountdownSeconds(61) is not null, "invalid countdown 61s");

    var safeSteps = new List<BastionStepModel>
    {
        new() { Expect = "Select server:", Send = "2", SendNewline = true, TimeoutMs = 8000 }
    };
    Assert(HostSecurityValidator.ValidateBastionSteps(safeSteps) is null, "safe bastion step");

    var unsafeSteps = new List<BastionStepModel>
    {
        new() { Expect = "Enter OTP code:", Send = "123456", SendNewline = true, TimeoutMs = 8000 }
    };
    Assert(HostSecurityValidator.ValidateBastionSteps(unsafeSteps) is not null, "bastion validator must reject OTP");

    var unsafePwdSteps = new List<BastionStepModel>
    {
        new() { Expect = "请输入密码:", Send = "hunter2", SendNewline = true, TimeoutMs = 8000 }
    };
    Assert(HostSecurityValidator.ValidateBastionSteps(unsafePwdSteps) is not null, "bastion validator must reject Chinese password");

    const string hostJson = """
    {
      "id": "h-v3",
      "name": "prod-db",
      "username": "ops",
      "tier": "prod",
      "transport_mode": {
        "type": "bastion_shell",
        "steps": [{ "expect": "Host>", "send": "db-01", "send_newline": true, "timeout_ms": 5000 }],
        "ready_prompt": "$ "
      },
      "security_policy": {
        "allowed_write_paths": ["/srv/app"],
        "deny_paths": ["/etc"],
        "touch_id_sudo_enabled": true,
        "countdown_secs": 12
      },
      "endpoints": [{ "label": "LAN", "address": "10.0.0.5", "port": 22 }]
    }
    """;
    var host = JsonSerializer.Deserialize<HostItem>(hostJson, PorticoJson.Options)!;
    Assert(host.EffectiveTier == "prod", "host tier decode");
    Assert(host.EffectiveTransportMode.IsBastionShell && host.EffectiveTransportMode.Steps?.Count == 1, "bastion transport decode");
    Assert(host.EffectiveSecurityPolicy.TouchIdSudoEnabled && host.EffectiveSecurityPolicy.CountdownSecs == 12, "security policy decode");

    const string inspectJson = """
    {
      "name": "nginx.service",
      "manager": "systemd",
      "scope": "system",
      "active_state": "active",
      "sub_state": "running",
      "main_pid": 1024,
      "memory_bytes": 67108864,
      "listening_ports": [80, 443],
      "recent_errors": ["warn: worker reload"]
    }
    """;
    var svcInspect = JsonSerializer.Deserialize<ServiceInspectInfoModel>(inspectJson, PorticoJson.Options)!;
    Assert(svcInspect.MainPid == 1024 && svcInspect.ListeningPorts.SequenceEqual(new ushort[] { 80, 443 }), "service inspect decode");

    const string actionJson = """
    {
      "ok": false,
      "service": "nginx.service",
      "manager": "systemd",
      "action": "restart",
      "requires_privilege": true,
      "suggested_terminal_command": "sudo systemctl restart nginx.service",
      "message": "Interactive authentication required."
    }
    """;
    var svcAction = JsonSerializer.Deserialize<ServiceActionResultModel>(actionJson, PorticoJson.Options)!;
    Assert(!svcAction.Ok && svcAction.RequiresPrivilege && svcAction.SuggestedTerminalCommand!.Contains("sudo"), "service action decode");

    const string kbiJson = """
    {
      "challenge_id": "11111111-1111-1111-1111-111111111111",
      "host_name": "bastion",
      "username": "ops",
      "name": "2FA",
      "instructions": "Enter code",
      "prompts": [{ "prompt": "Code:", "echo": false }],
      "created_at": "2026-12-23T05:00:00Z",
      "expires_at": "2026-12-23T05:02:00Z"
    }
    """;
    var kbi = JsonSerializer.Deserialize<KbiChallengeModel>(kbiJson, PorticoJson.Options)!;
    Assert(kbi.HostName == "bastion" && kbi.Prompts.Count == 1 && !kbi.Prompts[0].Echo, "kbi challenge decode");

    string searchMsg = TerminalBridge.BuildSearchMessage("error", backward: true, caseSensitive: false);
    var searchNode = JsonNode.Parse(searchMsg)!;
    Assert(searchNode["type"]!.GetValue<string>() == "search" && searchNode["direction"]!.GetValue<string>() == "prev", "terminal search message");
    return Task.CompletedTask;
});

await RunTest("SecurityPolicyService preserves explicit null countdown_secs over real NamedPipeServerStream", async () =>
{
    string pipeName = $"portico-policy-test-{Guid.NewGuid():N}";
    string fullPipe = $@"\\.\pipe\{pipeName}";
    string? capturedRequest = null;

    using var server = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 2, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
    var serverTask = Task.Run(async () =>
    {
        await server.WaitForConnectionAsync();
        using var reader = new StreamReader(server, new UTF8Encoding(false), false, 4096, leaveOpen: true);
        using var writer = new StreamWriter(server, new UTF8Encoding(false), 4096, leaveOpen: true) { AutoFlush = true };
        capturedRequest = await reader.ReadLineAsync();
        var req = JsonNode.Parse(capturedRequest!)!;
        long id = req["id"]!.GetValue<long>();
        string resp = JsonSerializer.Serialize(new
        {
            id,
            result = new
            {
                id = "h-1",
                name = "stg-box",
                username = "ops",
                tier = "staging",
                endpoints = Array.Empty<object>()
            }
        });
        await writer.WriteLineAsync(resp);
    });

    var client = new DaemonClient(Path.GetTempPath(), fullPipe, TimeSpan.FromSeconds(5));
    var svc = new SecurityPolicyService(client);
    var updated = await svc.SetHostSecurityPolicyAsync("h-1", tier: "staging", clearCountdownSecs: true);
    await serverTask;

    Assert(updated.EffectiveTier == "staging", "updated host tier");
    Assert(capturedRequest is not null && capturedRequest.Contains("\"countdown_secs\":null", StringComparison.Ordinal),
        $"expected explicit countdown_secs:null in RPC request, got: {capturedRequest}");
});

await RunTest("CommandSuggestionItem JSON roundtrip & MetricsSummary formatting", () =>
{
    string json = """
    {
      "id": "11111111-1111-1111-1111-111111111111",
      "skeleton_hash": "abcd1234ef567890",
      "suggested_name": "cmd-dotnet-build",
      "description": "以 {{config}} 配置构建 .NET 项目（{{path}}）",
      "host_name": "主 windows",
      "os_family": "windows",
      "skeleton_template": "dotnet build {{path}} -c {{config}}",
      "inferred_params": [
        { "name": "path", "description": "路径", "required": true, "default_value": "Portico.sln", "sample_values": ["Portico.sln"] },
        { "name": "config", "description": "构建配置", "required": true, "default_value": "Release", "sample_values": ["Release"] }
      ],
      "inferred_risk": "controlled",
      "success_count": 4,
      "prevented_retries": 3,
      "shell_friction_bonus": 5,
      "friction_score": 18,
      "sample_commands": ["dotnet build Portico.sln -c Release"],
      "last_seen_at": "2026-12-23T08:00:00Z",
      "status": "pending"
    }
    """;
    var item = JsonSerializer.Deserialize<CommandSuggestionItem>(json, PorticoJson.Options)!;
    Assert(item.SuggestedName == "cmd-dotnet-build", "suggestion name");
    Assert(item.Description == "以 {{config}} 配置构建 .NET 项目（{{path}}）", "suggestion description");
    Assert(item.InferredParams.Count == 2, "suggestion inferred params");
    Assert(item.MetricsSummary == "在 主 windows 成功 4 次 · 曾重试 3 次", $"unexpected summary: {item.MetricsSummary}");
    return Task.CompletedTask;
});

await Portico.Windows.Tests.FluentDialogAndOverlayTests.RunAllAsync(RunTest, Assert);
await Portico.Windows.Tests.CoreDialogsTests.RunUnitTestsAsync(RunTest, Assert);
await Portico.Windows.Tests.FileAndVaultDialogsTests.RunUnitTestsAsync(RunTest, Assert);
await Portico.Windows.Tests.MainShellContentDialogWiringTests.RunUnitTestsAsync(RunTest, Assert);
await Portico.Windows.Tests.FilesCommandsDialogAndQaRenderTests.RunUnitTestsAsync(RunTest, Assert);

await RunTest("WPF STA CardRow narrow truncation (Grid Auto/*/Auto) & read-only service single log button", () =>
{
    Portico.Windows.Tests.CardRowTruncationAndActionTests.RunAll(Assert);
    return Task.CompletedTask;
});

await RunTest("WPF STA UI Automation: NavigationView left tabs hit-test & click, TitleBar toggles, HostDetail, Approval & KBI dialogs", () =>
{
    Portico.Windows.Tests.UiAutomationTests.RunAll(Assert);
    return Task.CompletedTask;
});

Console.WriteLine($"\nResult: {passed} passed, {failed} failed.");
Environment.Exit(failed == 0 ? 0 : 1);
