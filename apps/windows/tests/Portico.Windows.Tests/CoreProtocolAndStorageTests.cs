using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Portico.Windows.Controls;
using Portico.Windows.Models;
using Portico.Windows.Services;
using Portico.Windows.Themes;

namespace Portico.Windows.Tests;

internal static class CoreProtocolAndStorageTests
{
    public static async Task RunAllAsync(
        Func<string, Func<Task>, Task> runTest,
        Action<bool, string> assert)
    {
        await runTest("FNV-1a 64-bit pipe hash matches Rust portico_core::paths::stable_path_hash", () =>
        {
            const string samplePath = @"C:\Users\alice\AppData\Local\portico\portico\data";
            ulong hash = DaemonClient.ComputeStablePathHash(samplePath);
            assert(hash == 0xb4cb36e7764c8cd0UL, $"expected 0xb4cb36e7764c8cd0, got 0x{hash:x16}");

            string pipe = DaemonClient.ResolveDefaultPipeEndpoint(samplePath);
            assert(pipe == @"\\.\pipe\portico-daemon-b4cb36e7764c8cd0", $"unexpected pipe: {pipe}");
            assert(DaemonClient.StripPipePrefix(pipe) == "portico-daemon-b4cb36e7764c8cd0", "StripPipePrefix mismatch");
            return Task.CompletedTask;
        });

        await runTest("DisplayFormatters format bytes, speed, uptime, groups, endpoints, and sorting", () =>
        {
            assert(DisplayFormatters.FormatBytes(null) == "—", "null bytes");
            assert(DisplayFormatters.FormatBytes(512) == "512 B", "bytes");
            assert(DisplayFormatters.FormatBytes(1536) == "1.5 KiB", "kib");
            assert(DisplayFormatters.FormatSpeed(2048) == "2.0 KiB/s", "speed");
            assert(DisplayFormatters.FormatUptime(90061) == "1d 1h", "uptime days");
            assert(DisplayFormatters.FormatUptime(3660) == "1h 1m", "uptime hours");
            assert(DisplayFormatters.StripAnsi("\x1b[32mhello\x1b[0m") == "hello", "strip ansi");
            assert(DisplayFormatters.OsBadge("Microsoft Windows 11 Pro") == "WIN", "os badge win");
            assert(DisplayFormatters.OsBadge("Ubuntu 26.04 LTS") == "LNX", "os badge lnx");

            var host = new HostItem
            {
                Name = "gpu-lab", Group = "imported", Username = "dev",
                Endpoints =
                [
                    new HostEndpoint { Label = "Public", Address = "1.2.3.4", Port = 2222, Priority = 1 },
                    new HostEndpoint { Label = "LAN", Address = "192.168.8.10", Port = 22, Priority = 0 }
                ]
            };
            assert(DisplayFormatters.HostDisplayGroup(host) == "Hosts", "imported group maps to Hosts");
            assert(DisplayFormatters.PrimaryEndpointLabel(host) == "192.168.8.10", "lowest priority endpoint wins");
            assert(DisplayFormatters.HostMatchesQuery(host, "192.168"), "endpoint address searchable");

            var sorted = DisplayFormatters.SortRemoteEntries(
            [
                new RemoteFileEntry { Name = ".env", IsDir = false },
                new RemoteFileEntry { Name = "zeta.txt", IsDir = false },
                new RemoteFileEntry { Name = "alpha", IsDir = true }
            ], showHidden: false);
            assert(sorted.Count == 2 && sorted[0].Name == "alpha" && sorted[1].Name == "zeta.txt", "dir-first sort & dotfile filter");
            return Task.CompletedTask;
        });

        await runTest("FingerprintMismatchInfo parses daemon conflict errors accurately", () =>
        {
            var parsed = FingerprintMismatchInfo.Parse(
                "host fingerprint mismatch for 'mt6000': expected SHA256:AAAA, got SHA256:BBBB");
            assert(parsed is not null, "should parse mismatch");
            assert(parsed!.Expected == "SHA256:AAAA", $"unexpected expected: {parsed.Expected}");
            assert(parsed.Actual == "SHA256:BBBB", $"unexpected actual: {parsed.Actual}");
            assert(FingerprintMismatchInfo.Parse("connection timeout") is null, "non-mismatch returns null");
            return Task.CompletedTask;
        });

        await runTest("UiPreferencesStore & TerminalPalettes & GlobalHotkeyService presets", () =>
        {
            string tmpDir = Path.Combine(Path.GetTempPath(), $"portico-prefs-test-{Guid.NewGuid():N}");
            try
            {
                var defaults = new UiPreferences();
                assert(!defaults.LaunchAtLogin && !defaults.SilentTrayMode && !defaults.PersistentTerminalTmux && defaults.TmuxIdleTtlMins == 480,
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
                assert(loaded.Appearance == "light", "appearance roundtrip");
                assert(loaded.TerminalTheme == "nord", "terminal theme roundtrip");
                assert(Math.Abs(loaded.TerminalFontSize - 14.5) < 0.01, "font size roundtrip");
                assert(loaded.FleetLayout == "list", "fleet layout roundtrip");
                assert(loaded.GlobalHotkeyPreset == "Alt+Space", "hotkey preset roundtrip");
                assert(loaded.LaunchAtLogin && loaded.SilentTrayMode && loaded.PersistentTerminalTmux && loaded.TmuxIdleTtlMins == 1440,
                    "macOS parity preference fields roundtrip");

                string normalCmd = WindowsAutoStartService.BuildLaunchCommand(@"C:\Program Files\Portico\Portico.exe", silentTrayMode: false);
                string silentCmd = WindowsAutoStartService.BuildLaunchCommand(@"C:\Program Files\Portico\Portico.exe", silentTrayMode: true);
                assert(normalCmd == "\"C:\\Program Files\\Portico\\Portico.exe\"", $"unexpected normal auto-start cmd: {normalCmd}");
                assert(silentCmd == "\"C:\\Program Files\\Portico\\Portico.exe\" --background", $"unexpected silent auto-start cmd: {silentCmd}");

                if (OperatingSystem.IsWindows())
                {
                    string testSubKey = $@"Software\PorticoTests\AutoStart_{Guid.NewGuid():N}";
                    try
                    {
                        var enableRes = WindowsAutoStartService.Apply(true, true, @"C:\Portico\Portico.exe", testSubKey, "PorticoTest");
                        assert(enableRes.Success, $"HKCU auto-start apply failed: {enableRes.ErrorMessage}");
                        var stateOn = WindowsAutoStartService.Query(testSubKey, "PorticoTest");
                        assert(stateOn.Enabled && stateOn.SilentBackground, "HKCU query must report Enabled + SilentBackground");

                        var disableRes = WindowsAutoStartService.Apply(false, false, null, testSubKey, "PorticoTest");
                        assert(disableRes.Success, $"HKCU auto-start disable failed: {disableRes.ErrorMessage}");
                        var stateOff = WindowsAutoStartService.Query(testSubKey, "PorticoTest");
                        assert(!stateOff.Enabled, "HKCU query must report Enabled=false after removal");
                    }
                    finally
                    {
                        try { Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(testSubKey, throwOnMissingSubKey: false); } catch { }
                    }
                }

                assert(TerminalPalettes.All.Count == 6, "6 curated terminal palettes");
                assert(TerminalPalettes.IsFollowTheme("auto") && TerminalPalettes.IsFollowTheme("follow_theme") && !TerminalPalettes.IsFollowTheme("obsidian"), "Follow Theme detection");
                assert(TerminalPalettes.Resolve("auto", AppThemeMode.Light).Id == "paper_light", "auto light -> paper_light");
                assert(TerminalPalettes.Resolve("auto", AppThemeMode.Dark).Id == "obsidian", "auto dark -> obsidian");
                assert(TerminalPalettes.ResolveChrome("auto", AppThemeMode.Light).IsLight, "auto light resolves light chrome");
                assert(!TerminalPalettes.ResolveChrome("auto", AppThemeMode.Dark).IsLight, "auto dark resolves dark chrome");
                assert(!TerminalPalettes.ResolveChrome("obsidian", AppThemeMode.Light).IsLight, "obsidian stays dark chrome in light app mode");

                var (mods, vk) = GlobalHotkeyService.ParsePreset("Alt+Space");
                assert(mods == 0x0001 && vk == 0x20, "Alt+Space hotkey parse");
                assert(ConPtySession.IsConPtyAvailable(), "Windows ConPTY CreatePseudoConsole should be available");
            }
            finally
            {
                if (Directory.Exists(tmpDir))
                    Directory.Delete(tmpDir, recursive: true);
            }
            return Task.CompletedTask;
        });

        await runTest("WindowsKeyStore DPAPI CurrentUser encrypt/decrypt roundtrip", () =>
        {
            string tmpDir = Path.Combine(Path.GetTempPath(), $"portico-dpapi-test-{Guid.NewGuid():N}");
            try
            {
                var ks = new WindowsKeyStore(tmpDir);
                assert(!ks.GetStatus().HasKey, "initial status should have no key");
                var (key1, backend1) = ks.LoadOrCreateKey();
                assert(backend1 == "windows_dpapi", "backend should be windows_dpapi");
                assert(key1.Length >= 32, "key length");

                string? loaded = ks.LoadKey();
                assert(loaded == key1, "loaded DPAPI key must match created key");
                assert(ks.GetStatus().HasKey, "status should report HasKey=true");

                string rawDisk = File.ReadAllText(ks.KeyFilePath, Encoding.Latin1);
                assert(!rawDisk.Contains(key1), "DPAPI file must not store plaintext");
            }
            finally
            {
                if (Directory.Exists(tmpDir))
                    Directory.Delete(tmpDir, recursive: true);
            }
            return Task.CompletedTask;
        });

        await runTest("DaemonClient JSON-RPC over real Windows NamedPipeServerStream", async () =>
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
                assert(method == "daemon.status", $"unexpected method: {method}");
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

            assert(status.Version == "0.1.0", "version mismatch");
            assert(status.Pid == 4242, "pid mismatch");
            assert(status.HostCount == 3, "host_count mismatch");
            assert(status.VaultUnlocked, "vault_unlocked mismatch");
        });

        await runTest("macOS parity: HostKeyAlias SSH command, network speed, auth guidance & Rust snapshot JSON", () =>
        {
            assert(DisplayFormatters.FormatNetworkSpeed(null) == "—", "null net speed");
            assert(DisplayFormatters.FormatNetworkSpeed(512) == "512 B/s", "B/s");
            assert(DisplayFormatters.FormatNetworkSpeed(2048) == "2.0 KB/s", "KB/s");
            assert(DisplayFormatters.FormatNetworkSpeed(3 * 1024 * 1024) == "3.0 MB/s", "MB/s");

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
            assert(sharedCmd == "ssh -o HostKeyAlias=portico-id-office -o CheckHostIP=no root@192.168.8.1",
                $"unexpected shared-IP ssh cmd: {sharedCmd}");

            string soloCmd = DisplayFormatters.FormatSshCommand(uniqueBox, null, [homeRouter, officeRouter, uniqueBox]);
            assert(soloCmd == "ssh -p 2222 dev@10.0.0.9", $"unexpected solo ssh cmd: {soloCmd}");

            assert(DisplayFormatters.FormatAuthGuidanceSummary(new AuthFailureGuidance { VaultLocked = true })
                .Contains("解锁密钥库"), "vault locked guidance");
            assert(DisplayFormatters.FormatAuthGuidanceSummary(new AuthFailureGuidance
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
            assert(decoded.System?.OsName == "Ubuntu 24.04" && decoded.System.CpuCores == 16, "system_info decode");
            assert(Math.Abs(decoded.Memory!.Percent - 50.0) < 0.01, "computed memory percent");
            assert(decoded.Disks.Count == 1 && decoded.Disks[0].Mount == "/" && Math.Abs(decoded.Disks[0].Percent - 50.0) < 0.01, "disk mount_point + percent");
            assert(decoded.Gpus.Count == 1 && decoded.Gpus[0].TemperatureC == 55, "gpu temperature_celsius");
            assert(decoded.Network is not null && decoded.Network.RxBytesTotal == 9000, "network throughput decode");
            assert(decoded.AuthGuidance is not null && decoded.AuthGuidance.TriedSources.Count == 1, "auth_guidance decode");
            return Task.CompletedTask;
        });

        await runTest("Multi-monitor PerMonitorV2 text formatting & device-pixel scroll snapping", () =>
        {
            assert(ThemeManager.DefaultBackdrop == Wpf.Ui.Controls.WindowBackdropType.Tabbed, "DefaultBackdrop must be Mica Alt (Tabbed)");
            assert(ThemeManager.NormalizePreferenceMode("LIGHT") == "light", "normalize light");
            assert(ThemeManager.NormalizePreferenceMode("Dark") == "dark", "normalize dark");
            assert(ThemeManager.NormalizePreferenceMode("unknown") == "system", "normalize fallback to system");
            assert(ThemeManager.ResolveEffectiveTheme("light", () => AppThemeMode.Dark) == AppThemeMode.Light, "explicit light overrides system");
            assert(ThemeManager.ResolveEffectiveTheme("dark", () => AppThemeMode.Light) == AppThemeMode.Dark, "explicit dark overrides system");
            assert(ThemeManager.ResolveEffectiveTheme("system", () => AppThemeMode.Dark) == AppThemeMode.Dark, "system resolves dark");
            assert(ThemeManager.ResolveEffectiveTheme("system", () => AppThemeMode.Light) == AppThemeMode.Light, "system resolves light");

            assert(ThemeManager.ResolveTextFormattingMode(1.0) == System.Windows.Media.TextFormattingMode.Ideal, "100% scale uses Ideal DirectWrite shaping");
            assert(ThemeManager.ResolveTextFormattingMode(1.25) == System.Windows.Media.TextFormattingMode.Ideal, "125% scale uses Ideal DirectWrite shaping");
            assert(ThemeManager.ResolveTextFormattingMode(1.5) == System.Windows.Media.TextFormattingMode.Ideal, "150% scale uses Ideal DirectWrite shaping");
            assert(ThemeManager.ResolveTextFormattingMode(1.75) == System.Windows.Media.TextFormattingMode.Ideal, "175% scale uses Ideal DirectWrite shaping");

            double snapped125 = SmoothScrollBehavior.SnapOffsetToDevicePixels(100.37, 1.25);
            assert(Math.Abs(snapped125 * 1.25 - Math.Round(snapped125 * 1.25)) < 1e-6, $"125% scroll offset not snapped: {snapped125}");
            double snapped150 = SmoothScrollBehavior.SnapOffsetToDevicePixels(42.22, 1.5);
            assert(Math.Abs(snapped150 * 1.5 - Math.Round(snapped150 * 1.5)) < 1e-6, $"150% scroll offset not snapped: {snapped150}");
            return Task.CompletedTask;
        });

        await runTest("TerminalBridge xterm.js framing, bounded VT buffer & ANSI theme payloads", () =>
        {
            byte[] sample = Encoding.UTF8.GetBytes("\x1b[32mhello 世界\x1b[0m\r\n");
            string writeJson = TerminalBridge.BuildWriteMessage(sample);
            var writeNode = JsonNode.Parse(writeJson)!;
            assert(writeNode["type"]!.GetValue<string>() == "write", "write message type");
            byte[] roundtrip = Convert.FromBase64String(writeNode["data"]!.GetValue<string>());
            assert(roundtrip.SequenceEqual(sample), "base64 VT payload exact roundtrip");

            var rawBuf = new List<byte>();
            TerminalBridge.AppendBoundedBytes(rawBuf, new byte[60], maxBytes: 100, keepBytes: 60);
            TerminalBridge.AppendBoundedBytes(rawBuf, new byte[60], maxBytes: 100, keepBytes: 60);
            assert(rawBuf.Count == 60, $"bounded buffer should trim to 60 bytes, got {rawBuf.Count}");

            var darkPal = TerminalPalettes.Resolve("obsidian", AppThemeMode.Dark);
            var darkThemeNode = JsonNode.Parse(TerminalBridge.BuildThemeMessage(darkPal, 13.0))!;
            assert(darkThemeNode["type"]!.GetValue<string>() == "theme", "theme msg type");
            assert(darkThemeNode["theme"]!["background"]!.GetValue<string>() == "#15171C", "obsidian bg");
            assert(darkThemeNode["theme"]!["green"]!.GetValue<string>() == "#34D399", "dark ansi green");

            var lightPal = TerminalPalettes.Resolve("paper_light", AppThemeMode.Light);
            var lightThemeNode = JsonNode.Parse(TerminalBridge.BuildThemeMessage(lightPal, 12.0))!;
            assert(lightThemeNode["theme"]!["background"]!.GetValue<string>() == "#F8F9FB", "paper light bg");
            return Task.CompletedTask;
        });
    }
}
