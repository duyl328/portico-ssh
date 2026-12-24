using System.IO;
using System.IO.Compression;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Portico.Windows.Models;
using Portico.Windows.Services;

namespace Portico.Windows.Tests;

internal static class DaemonSchemaAndSecurityTests
{
    public static async Task RunAllAsync(
        Func<string, Func<Task>, Task> runTest,
        Action<bool, string> assert)
    {
        await runTest("Real Rust daemon JSON schema parity: RemoteFileEntry, TransferJob, ContainerInspectInfo, SftpDirSize", () =>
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
            assert(entry.Size == 1048576, $"expected size_bytes 1048576, got {entry.Size}");
            assert(entry.SymlinkTarget == "/mnt/nvme/model.safetensors", "symlink_target decode");
            assert(entry.Owner == "jimmy" && entry.Group == "users", "owner/group decode");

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
            assert(job.Status == "failed", $"expected failed status, got {job.Status}");
            assert(job.EffectiveError == "connection reset", "failed message decode");
            assert(job.EffectiveBytesTransferred == 500, "completed_bytes decode");
            assert(Math.Abs((job.EffectiveSpeedBps ?? 0) - 12345.0) < 0.01, "speed_bytes_per_sec decode");
            assert(job.EffectiveLabel.Contains("weights.tar.gz") && job.EffectiveLabel.Contains("5090-gpu-lab"), "effective label");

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
            assert(inspect.GpuMemoryMb == 11240, "gpu_memory_mb decode");
            assert(inspect.PortBindings.Count == 1 && inspect.PortBindings[0].HostPort == 8000, "port_bindings decode");
            assert(inspect.Mounts.Count == 1 && !inspect.Mounts[0].ReadWrite, "mounts decode");
            assert(inspect.NetworkEndpoints.Count == 1 && inspect.NetworkEndpoints[0].IpAddress == "172.17.0.2", "network_endpoints decode");

            const string dirSizeJson = """{"host_id":"h1","path":"/srv","total_bytes":40960,"file_count":12}""";
            var ds = JsonSerializer.Deserialize<SftpDirSizeResultModel>(dirSizeJson, PorticoJson.Options)!;
            assert(ds.TotalBytes == 40960 && ds.FileCount == 12, "dir_size decode");

            const string tunnelJson = """{"id":"tun-1","host":"5090","local_port":8080,"remote_host":"127.0.0.1","remote_port":8000,"ttl_secs":3600}""";
            var tun = JsonSerializer.Deserialize<TunnelInfo>(tunnelJson, PorticoJson.Options)!;
            assert(tun.HostName == "5090", $"TunnelInfo should decode 'host' field, got '{tun.HostName}'");

            const string aiEventJson = """{"id":"e1","timestamp":"2026-12-21T08:00:00Z","session_id":"ai_1122aabb","source":"codex-cli","agent_kind":"codex","session_label":"portico-ssh","task":"更新系统软件包","action":"ai.exec","command":"sudo apt update","host":"5090","risk":"high_risk","status":"handed_over","duration_ms":42,"result_summary":"handed over","result_preview":"opened terminal","output_ref":"out-1"}""";
            var ev = JsonSerializer.Deserialize<AiActivityEvent>(aiEventJson, PorticoJson.Options)!;
            assert(ev.Status == "handed_over" && ev.ResultPreview == "opened terminal" && ev.OutputRef == "out-1", "AiActivityEvent handed_over + preview decode");
            assert(ev.ResolvedAgentKind == "codex" && ev.AgentDisplayName == "Codex" && ev.ResolvedSessionTag == "portico-ssh" && ev.Task == "更新系统软件包", "AiActivityEvent attribution decode");
            return Task.CompletedTask;
        });

        await runTest("P0 protocol payloads & handed_over status localization regression lock", () =>
        {
            assert(DisplayFormatters.FormatApprovalStateLabel("handed_over") == "终端接管", "handed_over approval label");
            assert(DisplayFormatters.FormatAiStatusLabel("handed_over") == "终端接管", "handed_over status label");
            assert(DisplayFormatters.ResolveAiStatusTone("handed_over") == "handover", "handed_over tone");
            assert(DisplayFormatters.FormatRiskLabel("high_risk") == "L3 高危", "high_risk label");

            var atomicPayload = Portico.Windows.Views.CommandsView.BuildAtomicRunPayload("h1", "gpu-check", new Dictionary<string, string> { ["n"] = "1" });
            assert(atomicPayload.ContainsKey("command") && !atomicPayload.ContainsKey("name") && (string?)atomicPayload["command"] == "gpu-check",
                "ai.run_atomic must send 'command' instead of 'name'");

            var pbPayload = Portico.Windows.Views.CommandsView.BuildPlaybookPayload("daily", "desc", ["cmd-1", "cmd-2"], "pb-1");
            assert(pbPayload["steps"] is List<string> stepList && stepList.SequenceEqual(["cmd-1", "cmd-2"]),
                "cmd.playbook_add/update must send Vec<String> steps");

            var agentPayload = Portico.Windows.Views.AiCenterView.BuildAgentInstallPayload(["codex"], includeMcp: true);
            assert(agentPayload.ContainsKey("targets") && agentPayload.ContainsKey("include_mcp") && !agentPayload.ContainsKey("agents"),
                "agent.install must send 'targets' and 'include_mcp'");
            return Task.CompletedTask;
        });

        await runTest("Daemon hot-restart safety guard protects active async jobs and transfers", () =>
        {
            var oldProc = new DateTime(2026, 12, 21, 10, 0, 0, DateTimeKind.Utc);
            var newerBin = oldProc.AddSeconds(10);

            var busyStatus = new DaemonStatus
            {
                ActiveAsyncJobs = 1,
                Capabilities = ["ai_async_exec", "sftp_pipelined"]
            };
            assert(!DaemonClient.ShouldRestartDaemon(busyStatus, newerBin, oldProc),
                "must NOT restart daemon when active async jobs are running");

            var idleStatus = new DaemonStatus
            {
                ActiveAsyncJobs = 0,
                ActiveTransfers = 0,
                Capabilities = ["ai_async_exec", "sftp_pipelined"]
            };
            assert(DaemonClient.ShouldRestartDaemon(idleStatus, newerBin, oldProc),
                "should restart idle daemon when newer binary is available");
            assert(!DaemonClient.ShouldRestartDaemon(idleStatus, oldProc.AddSeconds(1), oldProc),
                "should NOT restart when binary mtime delta <= 2s");

            var outdatedCaps = new DaemonStatus
            {
                ActiveAsyncJobs = 2,
                Capabilities = ["legacy_only"]
            };
            assert(DaemonClient.ShouldRestartDaemon(outdatedCaps, oldProc, oldProc),
                "must restart when required capabilities are missing");
            return Task.CompletedTask;
        });

        await runTest("HostMergeHelper detects same-fingerprint & suffix-sibling hosts and available local ports", () =>
        {
            var h1 = new HostItem { Id = "h1", Name = "lab-gpu", Username = "dev", Fingerprint = "SHA256:XYZ", Endpoints = [new HostEndpoint { Label = "LAN", Address = "192.168.1.10" }] };
            var h2 = new HostItem { Id = "h2", Name = "lab-gpu-tailscale", Username = "dev", Fingerprint = "SHA256:XYZ", Endpoints = [new HostEndpoint { Label = "TS", Address = "100.64.0.5" }] };
            var h3 = new HostItem { Id = "h3", Name = "office-nas-lan", Username = "root", Endpoints = [new HostEndpoint { Label = "LAN", Address = "10.0.0.2" }] };
            var h4 = new HostItem { Id = "h4", Name = "office-nas-vpn", Username = "root", Endpoints = [new HostEndpoint { Label = "VPN", Address = "10.8.0.2" }] };

            var suggestions = HostMergeHelper.DetectMergeSuggestions([h1, h2, h3, h4]);
            assert(suggestions.Count == 2, $"expected 2 merge suggestions, got {suggestions.Count}");
            assert(suggestions[0].Primary.Id == "h1" && suggestions[0].Secondary.Id == "h2", "fingerprint merge suggestion");
            assert(suggestions[1].Reason.Contains("office-nas"), "suffix sibling merge suggestion");

            int suggested = HostMergeHelper.SuggestAvailableLocalPort(54321);
            assert(suggested is >= 1 and <= 65535 && HostMergeHelper.IsLocalPortAvailable(suggested), "suggested local port should be bindable");
            return Task.CompletedTask;
        });

        await runTest("ChmodDialog rwx bitmask parsing & Docker exec/logs shell quoting", () =>
        {
            uint bits644 = Portico.Windows.Dialogs.ChmodDialog.ParsePermissions("-rw-r--r--");
            assert(bits644 == 0b110_100_100, $"expected 0644, got {Convert.ToString(bits644, 8)}");
            assert(Portico.Windows.Dialogs.ChmodDialog.FormatSymbolic(0b111_101_101) == "rwxr-xr-x", "0755 symbolic");

            string execCmd = Portico.Windows.Views.ContainersView.BuildDockerExecCommand("vllm-api");
            assert(execCmd.Contains("docker exec -it 'vllm-api'") && execCmd.Contains("exec bash || exec sh"), "docker exec cmd");

            string logsCmd = Portico.Windows.Views.ContainersView.BuildDockerLogsCommand("app's-pod");
            assert(logsCmd.Contains("docker logs --tail 100 -f 'app'\\''s-pod'"), $"unsafe logs quoting: {logsCmd}");
            return Task.CompletedTask;
        });

        await runTest("HostServicesReport decodes Rust JSON and filters starting/active/autostart services", () =>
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
            assert(report.Summary.Starting == 1 && report.Summary.AutoStartEnabled == 3, "summary decode");
            var active = report.Filter("active", includeSystem: false);
            assert(active.Count == 2 && active[0].Name == "ai-worker.service", "active filter hides system");
            var autostart = report.Filter("autostart", includeSystem: false);
            assert(autostart.Count == 3 && autostart[2].IsAutoStartInactive, "autostart filter + inactive flag");
            return Task.CompletedTask;
        });

        await runTest("ClientLogger.Sanitize scrubs PEM keys, passwords, tokens, OTP, SSH keys and keeps UTF-8", () =>
        {
            string pemInput = "before\n-----BEGIN OPENSSH PRIVATE KEY-----\nb3BlbnNzaC1rZXktdjEAAAAABG5vbmU=\n-----END OPENSSH PRIVATE KEY-----\nafter";
            string pemOut = ClientLogger.Sanitize(pemInput);
            assert(!pemOut.Contains("b3BlbnNzaC1rZXktdjE"), "PEM private key body must be redacted");
            assert(pemOut.Contains("[REDACTED_PRIVATE_KEY]") && pemOut.Contains("before") && pemOut.Contains("after"), "PEM placeholder & surrounding context");

            string secretsInput =
                "中文诊断日志：password=MyS3cret! passwd='abc' sudo_password=rootpwd123 "
                + "{\"passphrase\":\"vault-pass-99\",\"api_key\":\"sk-live-987654321\",\"otp\":123456,\"totp\":\"654321\"} "
                + "Authorization: Bearer eyJhbGciOiJIUzI1NiJ9.payload.sig "
                + "key=ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIOMqqnkVzrm0SdG6UOoqKLsabgH5C9okWi0dh2l9GKJl user@box";
            string clean = ClientLogger.Sanitize(secretsInput);
            assert(clean.Contains("中文诊断日志"), "Chinese UTF-8 must be preserved");
            assert(!clean.Contains("MyS3cret!"), "password must be scrubbed");
            assert(!clean.Contains("rootpwd123"), "sudo_password must be scrubbed");
            assert(!clean.Contains("vault-pass-99"), "JSON passphrase must be scrubbed");
            assert(!clean.Contains("sk-live-987654321"), "JSON api_key must be scrubbed");
            assert(!clean.Contains("123456"), "JSON numeric otp must be scrubbed");
            assert(!clean.Contains("654321"), "JSON totp must be scrubbed");
            assert(!clean.Contains("eyJhbGciOiJIUzI1NiJ9"), "Bearer token must be scrubbed");
            assert(!clean.Contains("AAAAC3NzaC1lZDI1NTE5"), "ssh-ed25519 key blob must be scrubbed");

            string truncated = ClientLogger.Sanitize(new string('A', 200), maxLen: 40);
            assert(truncated.Length == 40 && truncated.EndsWith("..."), $"expected 40-char truncated string, got {truncated.Length}");
            return Task.CompletedTask;
        });

        await runTest("ClientLogger JSONL rolling write, readback, pruning, crash log & ExportOfflineZipFallback", () =>
        {
            string tmpDir = Path.Combine(Path.GetTempPath(), $"portico-logger-test-{Guid.NewGuid():N}");
            try
            {
                string logsDir = Path.Combine(tmpDir, "logs");
                Directory.CreateDirectory(logsDir);
                string expiredLog = Path.Combine(logsDir, "windows-gui-2020-01-01.jsonl");
                File.WriteAllText(expiredLog, "{\"ts\":\"2020-01-01T00:00:00Z\",\"level\":\"info\",\"category\":\"ui\",\"event\":\"old\"}\n");

                var logger = new ClientLogger(tmpDir, @"\\.\pipe\portico-test");
                assert(!File.Exists(expiredLog), "14-day retention must prune expired windows-gui log on init");

                logger.Info("lifecycle", "startup", "中文启动完成", host: "win11-dev");
                logger.Warn("ipc", "rpc.slow", "method=host.probe_all password=LeakCheck1", durationMs: 1450);
                logger.Exception("sftp", "upload.failed", new InvalidOperationException("token=SecretTok999 failed"), host: "5090-gpu-lab");

                var entries = logger.ReadRecentLocalLogs(50);
                assert(entries.Count == 3, $"expected 3 local JSONL entries, got {entries.Count}");
                assert(entries.All(e => e.Source == "windows-wpf"), "all local entries must carry source=windows-wpf");
                assert(entries.Any(e => e.Category == "lifecycle" && e.Detail == "中文启动完成"), "Chinese UTF-8 JSONL roundtrip");
                assert(entries.All(e => !(e.Detail?.Contains("LeakCheck1") ?? false)), "JSONL must not persist password");
                assert(entries.All(e => !(e.Detail?.Contains("SecretTok999") ?? false)), "JSONL must not persist token");
                assert(entries.Any(e => e.Category == "sftp" && e.ErrorCode == nameof(InvalidOperationException)), "Exception error_code recorded");

                string daemonLog = Path.Combine(logsDir, $"porticod-{DateTime.UtcNow:yyyy-MM-dd}.jsonl");
                File.WriteAllText(daemonLog,
                    "{\"ts\":\"2026-12-23T06:00:00Z\",\"level\":\"error\",\"category\":\"ssh\",\"event\":\"auth_fail\",\"detail\":\"sudo_password=UltraSecret99\"}\n");
                logger.AppendCrashReport(new Exception("crash with passphrase=VaultCrashPwd"), "TaskScheduler.UnobservedTaskException");

                string crashFile = Path.Combine(logsDir, "windows-gui-crashes.log");
                assert(File.Exists(crashFile), "windows-gui-crashes.log must exist");
                string crashText = File.ReadAllText(crashFile);
                assert(crashText.Contains("TaskScheduler.UnobservedTaskException") && !crashText.Contains("VaultCrashPwd"),
                    "crash log must record origin and scrub secrets");

                var zipRes = logger.ExportOfflineZipFallback("用户反馈 Bearer SuperSecretBearerToken");
                assert(zipRes.IsOfflineFallback && zipRes.Format == "zip", "offline fallback metadata");
                assert(File.Exists(zipRes.OutputPath) && zipRes.BytesWritten > 0, "offline ZIP file created");
                assert((zipRes.FilesIncluded ?? 0) >= 4, $"expected >=4 files in ZIP, got {zipRes.FilesIncluded}");

                using var archive = ZipFile.OpenRead(zipRes.OutputPath);
                var names = archive.Entries.Select(e => e.FullName).ToHashSet(StringComparer.OrdinalIgnoreCase);
                assert(names.Contains("client_env.json"), "ZIP must contain client_env.json");
                assert(names.Contains("user_note.txt"), "ZIP must contain user_note.txt");
                assert(names.Any(n => n.StartsWith("logs/windows-gui-", StringComparison.OrdinalIgnoreCase) && n.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase)),
                    "ZIP must contain windows-gui JSONL");
                assert(names.Contains("logs/windows-gui-crashes.log"), "ZIP must contain windows-gui-crashes.log");
                assert(names.Any(n => n.StartsWith("logs/porticod-", StringComparison.OrdinalIgnoreCase)), "ZIP must contain porticod JSONL");

                foreach (var entry in archive.Entries)
                {
                    using var sr = new StreamReader(entry.Open(), Encoding.UTF8);
                    string body = sr.ReadToEnd();
                    assert(!body.Contains("UltraSecret99"), $"secret leaked in {entry.FullName}");
                    assert(!body.Contains("SuperSecretBearerToken"), $"bearer leaked in {entry.FullName}");
                    assert(!body.Contains("VaultCrashPwd"), $"crash secret leaked in {entry.FullName}");
                    assert(!body.Contains("LeakCheck1"), $"password leaked in {entry.FullName}");
                    if (entry.FullName == "user_note.txt")
                        assert(body.Contains("用户反馈"), "user_note.txt must preserve Chinese note");
                }
            }
            finally
            {
                if (Directory.Exists(tmpDir))
                    Directory.Delete(tmpDir, recursive: true);
            }
            return Task.CompletedTask;
        });

        await runTest("v3 SecurityPolicy, BastionShell validator, JIT, KBI & ServiceInspect/Action JSON parity", () =>
        {
            assert(HostTierHelper.Normalize("PRODUCTION") == "prod", "tier normalize");
            assert(HostTierHelper.ShortBadge("read_only") == "RO", "tier short badge");
            assert(HostSecurityValidator.ValidateCountdownSeconds(10) is null, "valid countdown 10s");
            assert(HostSecurityValidator.ValidateCountdownSeconds(0) is not null, "invalid countdown 0s");
            assert(HostSecurityValidator.ValidateCountdownSeconds(61) is not null, "invalid countdown 61s");

            var safeSteps = new List<BastionStepModel>
            {
                new() { Expect = "Select server:", Send = "2", SendNewline = true, TimeoutMs = 8000 }
            };
            assert(HostSecurityValidator.ValidateBastionSteps(safeSteps) is null, "safe bastion step");

            var unsafeSteps = new List<BastionStepModel>
            {
                new() { Expect = "Enter OTP code:", Send = "123456", SendNewline = true, TimeoutMs = 8000 }
            };
            assert(HostSecurityValidator.ValidateBastionSteps(unsafeSteps) is not null, "bastion validator must reject OTP");

            var unsafePwdSteps = new List<BastionStepModel>
            {
                new() { Expect = "请输入密码:", Send = "hunter2", SendNewline = true, TimeoutMs = 8000 }
            };
            assert(HostSecurityValidator.ValidateBastionSteps(unsafePwdSteps) is not null, "bastion validator must reject Chinese password");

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
            assert(host.EffectiveTier == "prod", "host tier decode");
            assert(host.EffectiveTransportMode.IsBastionShell && host.EffectiveTransportMode.Steps?.Count == 1, "bastion transport decode");
            assert(host.EffectiveSecurityPolicy.TouchIdSudoEnabled && host.EffectiveSecurityPolicy.CountdownSecs == 12, "security policy decode");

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
            assert(svcInspect.MainPid == 1024 && svcInspect.ListeningPorts.SequenceEqual(new ushort[] { 80, 443 }), "service inspect decode");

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
            assert(!svcAction.Ok && svcAction.RequiresPrivilege && svcAction.SuggestedTerminalCommand!.Contains("sudo"), "service action decode");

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
            assert(kbi.HostName == "bastion" && kbi.Prompts.Count == 1 && !kbi.Prompts[0].Echo, "kbi challenge decode");

            string searchMsg = TerminalBridge.BuildSearchMessage("error", backward: true, caseSensitive: false);
            var searchNode = JsonNode.Parse(searchMsg)!;
            assert(searchNode["type"]!.GetValue<string>() == "search" && searchNode["direction"]!.GetValue<string>() == "prev", "terminal search message");
            return Task.CompletedTask;
        });

        await runTest("SecurityPolicyService preserves explicit null countdown_secs over real NamedPipeServerStream", async () =>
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

            assert(updated.EffectiveTier == "staging", "updated host tier");
            assert(capturedRequest is not null && capturedRequest.Contains("\"countdown_secs\":null", StringComparison.Ordinal),
                $"expected explicit countdown_secs:null in RPC request, got: {capturedRequest}");
        });

        await runTest("CommandSuggestionItem JSON roundtrip & MetricsSummary formatting", () =>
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
            assert(item.SuggestedName == "cmd-dotnet-build", "suggestion name");
            assert(item.Description == "以 {{config}} 配置构建 .NET 项目（{{path}}）", "suggestion description");
            assert(item.InferredParams.Count == 2, "suggestion inferred params");
            assert(item.MetricsSummary == "在 主 windows 成功 4 次 · 曾重试 3 次", $"unexpected summary: {item.MetricsSummary}");
            return Task.CompletedTask;
        });
    }
}
