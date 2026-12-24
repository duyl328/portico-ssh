using System.IO;
using System.Text.Json;
using Portico.Windows.Models;

namespace Portico.Windows.Tests;

internal static class ModelsDecompositionAndLineLimitTests
{
    private static readonly string[] SplitModelFiles =
    [
        "PorticoModels.cs",
        "HostAndTelemetryModels.cs",
        "FilesAndTunnelModels.cs",
        "AiAndCommandModels.cs",
        "ServiceAndDiagModels.cs"
    ];

    public static async Task RunAllAsync(
        Func<string, Func<Task>, Task> runTest,
        Action<bool, string> assert)
    {
        await runTest("Split Portico.Windows.Models DTOs preserve namespace and JSON round-trip equivalence", () =>
        {
            VerifyNamespaces(assert);
            VerifyHostItemRoundTrip(assert);
            VerifyHostSnapshotRoundTrip(assert);
            VerifyTransferJobRoundTrip(assert);
            VerifyPortForwardRuleStatusRoundTrip(assert);
            VerifyApprovalRecordRoundTrip(assert);
            VerifyCommandSuggestionRoundTrip(assert);
            VerifyHostServicesReportRoundTrip(assert);
            VerifyFingerprintAndAiHelpers(assert);
            return Task.CompletedTask;
        });

        await runTest("Models/*.cs and all non-generated apps/windows .cs/.xaml files stay <= 600 lines (and P-001 InputHitTest guard)", () =>
        {
            VerifySourceLineLimits(assert);
            VerifyNoRawVisualHitTestInTests(assert);
            return Task.CompletedTask;
        });
    }

    private static void VerifyNamespaces(Action<bool, string> assert)
    {
        Type[] keyTypes =
        [
            typeof(PorticoJson),
            typeof(DaemonStatus),
            typeof(HostItem),
            typeof(FingerprintMismatchInfo),
            typeof(HostSnapshot),
            typeof(ContainerInspectInfoModel),
            typeof(RemoteFileEntry),
            typeof(TransferJob),
            typeof(PortForwardRuleStatusModel),
            typeof(ApprovalRecord),
            typeof(AiActivityEvent),
            typeof(CommandSuggestionItem),
            typeof(PolicyRuleItem),
            typeof(NetworkPolicyModel),
            typeof(DiagExportResultModel),
            typeof(HostServicesReport)
        ];

        foreach (Type type in keyTypes)
            assert(type.Namespace == "Portico.Windows.Models", $"{type.Name} moved out of Portico.Windows.Models ({type.Namespace})");
    }

    private static T RoundTrip<T>(T value, out string json)
    {
        json = JsonSerializer.Serialize(value, PorticoJson.Options);
        var restored = JsonSerializer.Deserialize<T>(json, PorticoJson.Options);
        return restored ?? throw new InvalidOperationException($"Deserializing {typeof(T).Name} returned null");
    }

    private static void VerifyHostItemRoundTrip(Action<bool, string> assert)
    {
        var original = new HostItem
        {
            Id = "h-prod-01",
            Name = "gpu-prod-01",
            Alias = "gpu1",
            Group = "prod",
            Tags = ["gpu", "ml"],
            Username = "ubuntu",
            ProxyJump = "bastion",
            Fingerprint = "SHA256:abc123",
            Tier = "production",
            Profile = new HostProfile
            {
                Purpose = "Training cluster",
                Architecture = "Nginx:443 SNI -> Caddy -> 3x-ui:2053",
                Hardware = "H100 x8",
                OsHint = "Ubuntu 24.04",
                WorkDir = "/srv/work",
                KeyServices = ["docker", "nvidia-persistenced"],
                Cautions = ["no reboot during jobs"],
                Workspaces = [new HostWorkspace { Name = "core", Root = "/srv/core", BuildCmd = "cargo build", TestCmd = "cargo test" }],
                DossierUpdatedAt = "2026-12-23T09:00:00Z",
                DossierUpdatedBy = "agent",
                HumanLockedFields = ["purpose"]
            },
            Endpoints = [new HostEndpoint { Id = "ep1", Label = "LAN", Address = "10.0.0.10", Port = 2222, Priority = 1, Locked = true }],
            Auth = new HostAuthRef { Type = "vault_key", SecretId = "sec-1" },
            TransportMode = TransportModeModel.Exec(),
            SecurityPolicy = new HostSecurityPolicyModel { AllowedWritePaths = ["/srv/work"], TouchIdSudoEnabled = true, CountdownSecs = 10 }
        };

        var copy = RoundTrip(original, out string json);
        assert(json.Contains("\"proxy_jump\":\"bastion\"", StringComparison.Ordinal), "HostItem should emit snake_case proxy_jump");
        assert(json.Contains("\"security_policy\":", StringComparison.Ordinal), "HostItem should emit security_policy");
        assert(!json.Contains("\"EffectiveTier\"", StringComparison.Ordinal), "HostItem must not serialize JsonIgnore EffectiveTier");
        assert(copy.Id == original.Id && copy.Name == original.Name && copy.Endpoints.Count == 1, "HostItem scalar/list mismatch");
        assert(copy.Endpoints[0].Port == 2222 && copy.Endpoints[0].Locked, "HostItem endpoint mismatch");
        assert(copy.Profile.Workspaces[0].BuildCmd == "cargo build", "HostItem workspace mismatch");
        assert(copy.Profile.Architecture == original.Profile.Architecture
               && copy.Profile.DossierUpdatedBy == "agent"
               && copy.Profile.HumanLockedFields.SequenceEqual(["purpose"]), "HostProfile living dossier mismatch");
        var legacyProfile = JsonSerializer.Deserialize<HostProfile>("{}", PorticoJson.Options)!;
        assert(legacyProfile.Architecture is null && legacyProfile.DossierUpdatedBy is null && legacyProfile.HumanLockedFields.Count == 0,
            "legacy empty HostProfile must deserialize cleanly");
        assert(copy.Auth?.SecretId == "sec-1", "HostItem auth mismatch");
        assert(copy.EffectiveTier == original.EffectiveTier && copy.EffectiveTransportMode.Type == "exec", "HostItem effective tier/transport mismatch");
        assert(copy.EffectiveSecurityPolicy.TouchIdSudoEnabled && copy.EffectiveSecurityPolicy.CountdownSecs == 10 &&
               copy.EffectiveSecurityPolicy.AllowedWritePaths.SequenceEqual(["/srv/work"]), "HostItem security_policy mismatch");
    }

    private static void VerifyHostSnapshotRoundTrip(Action<bool, string> assert)
    {
        var original = new HostSnapshot
        {
            HostId = "h-1",
            HostName = "node-1",
            Reachable = true,
            ActiveEndpoint = new EndpointHit { EndpointId = "ep1", Label = "WG", Address = "10.8.0.2", Port = 22, RttMs = 14 },
            System = new SystemInfo { OsName = "Linux", Kernel = "6.8", Arch = "x86_64", Hostname = "node-1", CpuModel = "EPYC", CpuCores = 32, UptimeSecs = 86400 },
            CpuPercent = 42.5,
            Memory = new UsageBytes { UsedBytes = 50, TotalBytes = 100 },
            Disks = [new DiskUsage { Mount = "/", Filesystem = "ext4", UsedBytes = 75, TotalBytes = 100 }],
            Gpus = [new GpuUsage { Name = "RTX 4090", UtilizationPercent = 66.0, TemperatureC = 58.0, MemoryUsedMb = 8192, MemoryTotalMb = 24576 }],
            Network = new NetworkThroughput { RxBytesPerSec = 1024, TxBytesPerSec = 2048, RxBytesTotal = 10000, TxBytesTotal = 20000 },
            Containers = [new ContainerSummary { Id = "c1", Name = "api", Image = "app:1", State = "running", Status = "Up 2h", MemoryUsedBytes = 1024 }],
            AuthGuidance = new AuthFailureGuidance { TriedSources = ["vault"], VaultLocked = true, RecommendedAction = "unlock", Summary = "Unlock vault" },
            AutoBoundLabel = "WG"
        };

        var copy = RoundTrip(original, out string json);
        assert(json.Contains("\"active_endpoint\":", StringComparison.Ordinal) && json.Contains("\"mount_point\":\"/\"", StringComparison.Ordinal),
            "HostSnapshot nested snake_case mismatch");
        assert(copy.Reachable && copy.ActiveEndpoint?.RttMs == 14 && copy.System?.CpuCores == 32, "HostSnapshot header/system mismatch");
        assert(Math.Abs((copy.Memory?.Percent ?? 0) - 50.0) < 0.001, "HostSnapshot Memory.Percent mismatch");
        assert(Math.Abs(copy.Disks[0].Percent - 75.0) < 0.001, "HostSnapshot DiskUsage.Percent mismatch");
        assert(copy.Gpus[0].MemoryTotalMb == 24576 && copy.Network?.TxBytesTotal == 20000, "HostSnapshot GPU/Network mismatch");
        assert(!string.IsNullOrWhiteSpace(copy.Containers[0].EffectiveMemoryDisplay), "ContainerSummary EffectiveMemoryDisplay mismatch");
        assert(copy.AuthGuidance?.VaultLocked == true, "HostSnapshot AuthGuidance mismatch");
    }

    private static void VerifyTransferJobRoundTrip(Action<bool, string> assert)
    {
        var original = new TransferJob
        {
            Id = "tx-1",
            Kind = "sftp_cross_host",
            Direction = "push",
            FileName = "model.bin",
            SourceLabel = "gpu-1",
            TargetLabel = "gpu-2",
            CompletedBytes = 512,
            BytesTransferred = 256,
            TotalBytes = 1024,
            SpeedBytesPerSec = 1024.5,
            SpeedBps = 512.0,
            Status = "running"
        };

        var copy = RoundTrip(original, out string json);
        assert(json.Contains("\"status\":\"running\"", StringComparison.Ordinal), "TransferJob string status should round-trip");
        assert(copy.Status == "running" && copy.EffectiveBytesTransferred == 512 && copy.EffectiveSpeedBps == 1024.5,
            "TransferJob computed effective values mismatch");
        assert(copy.EffectiveLabel == "model.bin (gpu-1 → gpu-2)", "TransferJob EffectiveLabel mismatch");

        const string failedJson = """{"id":"tx-2","kind":"upload","status":{"state":"failed","message":"disk full"},"bytes_transferred":10,"total_bytes":100}""";
        var failed = JsonSerializer.Deserialize<TransferJob>(failedJson, PorticoJson.Options)!;
        var failedRoundTrip = RoundTrip(failed, out _);
        assert(failedRoundTrip.Status == "failed" && failedRoundTrip.EffectiveError == "disk full",
            "TransferJob object status/error should survive round-trip");
    }

    private static void VerifyPortForwardRuleStatusRoundTrip(Action<bool, string> assert)
    {
        var original = new PortForwardRuleStatusModel
        {
            Rule = new PortForwardRuleModel
            {
                Id = "pf-1",
                HostId = "h-1",
                HostName = "db-prod",
                Kind = "local",
                Label = "Postgres",
                BindAddress = "127.0.0.1",
                LocalPort = 15432,
                RemoteHost = "127.0.0.1",
                RemotePort = 5432,
                AutoStart = true
            },
            Active = true,
            ActiveConnections = 3,
            AccessUrl = "http://127.0.0.1:15432",
            LastError = null
        };

        var copy = RoundTrip(original, out string json);
        assert(json.Contains("\"active_connections\":3", StringComparison.Ordinal), "PortForwardRuleStatusModel snake_case mismatch");
        assert(copy.Active && copy.ActiveConnections == 3 && copy.AccessUrl == original.AccessUrl, "PortForwardRuleStatusModel fields mismatch");
        assert(copy.Rule.KindFlag == "-L" && copy.Rule.RouteDescription.Contains("15432", StringComparison.Ordinal),
            "PortForwardRuleModel computed route mismatch");

        var socks = new PortForwardRuleModel { Kind = "dynamic_socks5", BindAddress = "127.0.0.1", LocalPort = 1080, HostName = "edge" };
        assert(socks.KindFlag == "-D" && socks.RouteDescription.StartsWith("SOCKS5 ", StringComparison.Ordinal), "SOCKS5 rule mismatch");
    }

    private static void VerifyApprovalRecordRoundTrip(Action<bool, string> assert)
    {
        var original = new ApprovalRecord
        {
            Id = "ap-1",
            HostName = "prod-web-1",
            Command = "systemctl restart nginx",
            Risk = "controlled",
            Reason = "deploy",
            State = "pending",
            Source = "mcp",
            HostCautions = ["peak traffic"],
            HostTier = "staging",
            Effect = PolicyEffectHelper.CountdownAuto,
            CountdownSecs = 15,
            MatchedRule = "rule-1",
            RequiresTouchId = false
        };

        var copy = RoundTrip(original, out string json);
        assert(json.Contains("\"countdown_secs\":15", StringComparison.Ordinal), "ApprovalRecord countdown_secs mismatch");
        assert(copy.IsCountdownAuto && copy.CanGrantJit && !copy.RequiresSudo && !copy.IsHandoverOnly,
            "ApprovalRecord computed policy flags mismatch");
        assert(copy.HostCautions.Count == 1 && copy.HostCautions[0] == "peak traffic", "ApprovalRecord HostCautions mismatch");
    }

    private static void VerifyCommandSuggestionRoundTrip(Action<bool, string> assert)
    {
        var original = new CommandSuggestionItem
        {
            Id = "cs-1",
            SkeletonHash = "hash-abc",
            SuggestedName = "Check GPU",
            Description = "Inspect GPU status",
            HostId = "h-gpu",
            HostName = "gpu-01",
            OsFamily = "posix",
            Workspace = "/srv/ml",
            SkeletonTemplate = "nvidia-smi -i {gpu}",
            InferredParams = [new InferredParamSpecItem { Name = "gpu", Description = "GPU index", DefaultValue = "0", SampleValues = ["0", "1"] }],
            InferredRisk = "read_only",
            SuccessCount = 5,
            PreventedRetries = 2,
            ShellFrictionBonus = 1,
            FrictionScore = 8,
            SampleCommands = ["nvidia-smi -i 0"],
            LastSeenAt = "2026-12-24T05:00:00Z",
            Status = "pending"
        };

        var copy = RoundTrip(original, out string json);
        assert(json.Contains("\"prevented_retries\":2", StringComparison.Ordinal), "CommandSuggestionItem prevented_retries mismatch");
        assert(copy.DisplayHost == "gpu-01" && copy.MetricsSummary.Contains("成功 5 次", StringComparison.Ordinal) && copy.MetricsSummary.Contains("重试 2 次", StringComparison.Ordinal),
            "CommandSuggestionItem computed metrics mismatch");
        assert(copy.InferredParams[0].SampleValues.SequenceEqual(["0", "1"]), "CommandSuggestionItem InferredParams mismatch");
        assert(CommandSuggestionItem.ResolveCommandPurpose("git status").Contains("Git", StringComparison.Ordinal),
            "ResolveCommandPurpose mismatch");
    }

    private static void VerifyHostServicesReportRoundTrip(Action<bool, string> assert)
    {
        var original = new HostServicesReport
        {
            HostId = "h-svc",
            HostName = "app-01",
            Managers = ["systemd"],
            Platform = "linux",
            Summary = new HostServicesSummary { Total = 2, Running = 1, Failed = 1, AutoStartEnabled = 2, AutoStartInactive = 1 },
            Services =
            [
                new HostServiceEntry { Name = "nginx", Manager = "systemd", State = "running", AutoStart = true, AutoStartState = "enabled", Pid = 1234 },
                new HostServiceEntry { Name = "dbus", Manager = "systemd", State = "failed", AutoStart = true, AutoStartState = "enabled", IsSystem = true }
            ],
            Warnings = ["partial sample"],
            SampledAt = "2026-12-24T05:00:00Z"
        };

        var copy = RoundTrip(original, out string json);
        assert(json.Contains("\"auto_start_inactive\":1", StringComparison.Ordinal), "HostServicesReport summary snake_case mismatch");
        assert(copy.Services.Count == 2 && copy.Services[0].IsRunning && copy.Services[0].StateLabel == "运行中",
            "HostServiceEntry running state mismatch");
        assert(copy.Services[1].IsFailed && copy.Services[1].IsAutoStartInactive && copy.Services[1].SupportsLifecycleActions,
            "HostServiceEntry failed state mismatch");
        assert(copy.Filter("starting", includeSystem: false).Count == 1, "Failed system service must remain visible in starting filter");
        assert(copy.Filter("all", includeSystem: false, query: "nginx").Single().Name == "nginx", "HostServicesReport query filter mismatch");
    }

    private static void VerifyFingerprintAndAiHelpers(Action<bool, string> assert)
    {
        var mismatch = FingerprintMismatchInfo.Parse("host key fingerprint mismatch: expected SHA256:aaa, got SHA256:bbb");
        assert(mismatch is { Expected: "SHA256:aaa", Actual: "SHA256:bbb" }, "FingerprintMismatchInfo.Parse mismatch");
        assert(AiAgentIdentityHelper.NormalizeKind("agy-runner") == "antigravity", "AiAgentIdentityHelper.NormalizeKind mismatch");
        var evt = new AiActivityEvent { SessionId = "ai_1234567890", Source = "codex" };
        assert(evt.ResolvedSessionTag == "#123456" && evt.SessionGroupKey == "sess:ai_1234567890", "AiActivityEvent attribution mismatch");
    }

    private static void VerifySourceLineLimits(Action<bool, string> assert)
    {
        string appsWindowsDir = ResolveAppsWindowsDirectory();
        string modelsDir = Path.Combine(appsWindowsDir, "src", "Portico.Windows", "Models");
        assert(Directory.Exists(modelsDir), $"Models directory not found: {modelsDir}");

        foreach (string expectedFile in SplitModelFiles)
        {
            string fullPath = Path.Combine(modelsDir, expectedFile);
            assert(File.Exists(fullPath), $"Expected split model file missing: {expectedFile}");
            int lines = File.ReadAllLines(fullPath).Length;
            assert(lines <= 350, $"Split model file {expectedFile} has {lines} lines (limit <= 350)");
        }

        foreach (string modelFile in Directory.EnumerateFiles(modelsDir, "*.cs", SearchOption.AllDirectories))
        {
            int lines = File.ReadAllLines(modelFile).Length;
            assert(lines <= 600, $"Model file {Path.GetFileName(modelFile)} has {lines} lines (limit <= 600)");
        }

        string[] scanRoots = [Path.Combine(appsWindowsDir, "src"), Path.Combine(appsWindowsDir, "tests")];
        var oversized = new List<string>();
        foreach (string root in scanRoots)
        {
            assert(Directory.Exists(root), $"Source root not found: {root}");
            foreach (string file in Directory.EnumerateFiles(root, "*.*", SearchOption.AllDirectories))
            {
                string ext = Path.GetExtension(file);
                if (!ext.Equals(".cs", StringComparison.OrdinalIgnoreCase) && !ext.Equals(".xaml", StringComparison.OrdinalIgnoreCase))
                    continue;
                string normalized = file.Replace('\\', '/');
                if (normalized.Contains("/bin/", StringComparison.OrdinalIgnoreCase) || normalized.Contains("/obj/", StringComparison.OrdinalIgnoreCase))
                    continue;
                int lines = File.ReadAllLines(file).Length;
                if (lines > 600)
                    oversized.Add($"{Path.GetRelativePath(appsWindowsDir, file)} ({lines} lines)");
            }
        }

        assert(oversized.Count == 0, $"Files exceeding 600 lines: {string.Join(", ", oversized)}");
    }

    private static void VerifyNoRawVisualHitTestInTests(Action<bool, string> assert)
    {
        string testsDir = Path.Combine(ResolveAppsWindowsDirectory(), "tests");
        assert(Directory.Exists(testsDir), $"Tests directory not found: {testsDir}");
        const string forbiddenCall = "VisualTreeHelper" + ".HitTest(";
        var offenders = new List<string>();
        foreach (string file in Directory.EnumerateFiles(testsDir, "*.cs", SearchOption.AllDirectories))
        {
            string normalized = file.Replace('\\', '/');
            if (normalized.Contains("/bin/", StringComparison.OrdinalIgnoreCase) || normalized.Contains("/obj/", StringComparison.OrdinalIgnoreCase))
                continue;
            string[] lines = File.ReadAllLines(file);
            for (int i = 0; i < lines.Length; i++)
            {
                string trimmed = lines[i].TrimStart();
                if (trimmed.StartsWith("//", StringComparison.Ordinal))
                    continue;
                if (trimmed.Contains(forbiddenCall, StringComparison.Ordinal))
                    offenders.Add($"{Path.GetFileName(file)}:{i + 1}");
            }
        }
        assert(offenders.Count == 0,
            $"P-001 regression: use win.InputHitTest instead of raw VisualTreeHelper.HitTest in STA tests ({string.Join(", ", offenders)})");
    }

    private static string ResolveAppsWindowsDirectory()
    {
        foreach (string start in new[] { AppContext.BaseDirectory, Environment.CurrentDirectory })
        {
            var dir = new DirectoryInfo(start);
            while (dir is not null)
            {
                string candidate = Path.Combine(dir.FullName, "apps", "windows");
                if (Directory.Exists(Path.Combine(candidate, "src", "Portico.Windows")))
                    return candidate;
                if (Directory.Exists(Path.Combine(dir.FullName, "src", "Portico.Windows")))
                    return dir.FullName;
                dir = dir.Parent;
            }
        }
        return Path.Combine(Environment.CurrentDirectory, "apps", "windows");
    }
}
