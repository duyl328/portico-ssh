using Portico.Windows.Models;

namespace Portico.Windows.QA;

public static partial class OffscreenRenderer
{
    private sealed record QaFixture(
        List<HostItem> Hosts,
        Dictionary<string, HostSnapshot> Snapshots,
        List<RemoteFileEntry> Files,
        List<TransferJob> Transfers,
        List<ApprovalRecord> Approvals,
        AiActivitySnapshot Activity,
        List<AtomicCommandItem> Commands,
        List<PlaybookItem> Playbooks,
        List<PolicyRuleItem> Policies,
        List<TelemetryLogEntryModel> Logs,
        string DockerInspect,
        List<PortForwardRuleStatusModel> TunnelRules,
        List<TunnelInfo> Tunnels,
        List<ListeningPort> Ports,
        List<JitGrantModel> JitGrants,
        KbiChallengeModel KbiChallenge,
        HostServicesReport Services);

    private static QaFixture BuildSampleFixtures()
    {
        var hosts = new List<HostItem>
        {
            new()
            {
                Id = "h-5090", Name = "5090-gpu-lab", Group = "Workstations", Username = "jimmy",
                Tier = "prod",
                SecurityPolicy = new HostSecurityPolicyModel { AllowedWritePaths = ["/home/dev/src", "/srv/portico-prod"], DenyPaths = ["/etc/ssh"], TouchIdSudoEnabled = true, CountdownSecs = 8 },
                Tags = ["rtx-5090", "ubuntu", "cuda"], Auth = new HostAuthRef { Type = "vault_secret" },
                Fingerprint = "SHA256:9fA4kLxQ2pR8vC7eT1nW0zH5mJ3yB6dU4sE8gK2wN1o",
                Endpoints =
                [
                    new HostEndpoint { Label = "LAN", Address = "192.168.8.142", Port = 22, Priority = 0 },
                    new HostEndpoint { Label = "Tailscale", Address = "100.84.19.12", Port = 22, Priority = 1 }
                ],
                Profile = new HostProfile
                {
                    Purpose = "CUDA training & Linux GTK4 build workstation",
                    Hardware = "RTX 5090 32GB · 60 GiB RAM · 24C",
                    OsHint = "Ubuntu 26.04.1 LTS",
                    Cautions = ["Active PyTorch training jobs run overnight — never reboot without checking nvidia-smi"],
                    Workspaces = [new HostWorkspace { Name = "portico-linux", Root = "/home/dev/src/portico-linux" }]
                }
            },
            new()
            {
                Id = "h-win", Name = "win11-dev-box", Group = "Workstations", Username = "dev",
                Tags = ["windows", "wpf", "rtx-5060"], Auth = new HostAuthRef { Type = "vault_secret" },
                Endpoints = [new HostEndpoint { Label = "LAN", Address = "192.168.8.237", Port = 22, Priority = 0 }],
                Profile = new HostProfile { Purpose = "Windows 11 WPF + MSVC build box", OsHint = "Windows 11 Pro" }
            },
            new()
            {
                Id = "h-jp", Name = "gomami-jp", Group = "Servers", Username = "root",
                Tier = "staging",
                SecurityPolicy = new HostSecurityPolicyModel { CountdownSecs = 10 },
                Tags = ["docker", "edge"], Auth = new HostAuthRef { Type = "external_key_file" },
                Endpoints = [new HostEndpoint { Label = "Public", Address = "45.77.21.88", Port = 22, Priority = 0 }],
                Profile = new HostProfile { Purpose = "Tokyo edge gateway & Docker apps", OsHint = "Debian 12" }
            },
            new()
            {
                Id = "h-router", Name = "mt6000-home", Group = "Network", Username = "root",
                Tags = ["openwrt"], Auth = new HostAuthRef { Type = "vault_secret" },
                Fingerprint = "SHA256:rNR2ZTQjX4R2iCpTxuESy1P5xAqZL16n95oQomXiTDw",
                Endpoints = [new HostEndpoint { Label = "LAN", Address = "192.168.8.1", Port = 22, Priority = 0 }],
                Profile = new HostProfile { Purpose = "Home OpenWrt router", OsHint = "OpenWrt 24.10" }
            },
            new()
            {
                Id = "h-auth", Name = "mt6000-office", Group = "Network", Username = "root",
                Tags = ["openwrt"], Auth = new HostAuthRef { Type = "agent_or_default" },
                Endpoints = [new HostEndpoint { Label = "LAN", Address = "192.168.8.1", Port = 22, Priority = 0 }],
                Profile = new HostProfile { Purpose = "Office OpenWrt router (needs auth)", OsHint = "OpenWrt 24.10" }
            }
        };

        var snaps = new Dictionary<string, HostSnapshot>
        {
            ["h-5090"] = new()
            {
                HostId = "h-5090", HostName = "5090-gpu-lab", Reachable = true,
                ActiveEndpoint = new EndpointHit { Label = "LAN", Address = "192.168.8.142", Port = 22, RttMs = 14 },
                System = new SystemInfo { OsName = "Ubuntu 26.04.1 LTS", Kernel = "7.0.0-14-generic", Arch = "x86_64", CpuCores = 24, UptimeSecs = 824100 },
                CpuPercent = 28.4,
                Memory = new UsageBytes { UsedBytes = 19_800_000_000, TotalBytes = 64_424_509_440, Percent = 30.7 },
                Disks =
                [
                    new DiskUsage { Mount = "/", UsedBytes = 612_000_000_000, TotalBytes = 1_000_000_000_000, Percent = 61.2 },
                    new DiskUsage { Mount = "/data", UsedBytes = 1_420_000_000_000, TotalBytes = 4_000_000_000_000, Percent = 35.5 }
                ],
                Gpus = [new GpuUsage { Name = "NVIDIA GeForce RTX 5090", UtilizationPercent = 42, TemperatureC = 54, MemoryUsedMb = 11240, MemoryTotalMb = 32607 }],
                Network = new NetworkThroughput { RxBytesPerSec = 18_400_000, TxBytesPerSec = 4_250_000, RxBytesTotal = 148_200_000_000, TxBytesTotal = 62_800_000_000 },
                Containers =
                [
                    new ContainerSummary { Id = "c1a2b3", Name = "vllm-inference", Image = "vllm/vllm-openai:latest", State = "running", Status = "Up 6 days", CpuPercent = 12.4, MemoryUsage = "4.2 GiB" },
                    new ContainerSummary { Id = "c2d3e4", Name = "caddy-proxy", Image = "caddy:2.9-alpine", State = "running", Status = "Up 12 days", CpuPercent = 0.4, MemoryUsage = "38 MiB" },
                    new ContainerSummary { Id = "c3f4a5", Name = "nightly-eval", Image = "pytorch/pytorch:2.6", State = "exited", Status = "Exited (0) 4h ago" }
                ]
            },
            ["h-win"] = new()
            {
                HostId = "h-win", HostName = "win11-dev-box", Reachable = true,
                ActiveEndpoint = new EndpointHit { Label = "LAN", Address = "192.168.8.237", Port = 22, RttMs = 4 },
                System = new SystemInfo { OsName = "Microsoft Windows 11 Pro", Arch = "AMD64", CpuCores = 16, UptimeSecs = 312400 },
                CpuPercent = 9.0,
                Memory = new UsageBytes { UsedBytes = 21_400_000_000, TotalBytes = 34_000_000_000, Percent = 63.0 },
                Disks = [new DiskUsage { Mount = @"C:\", UsedBytes = 417_600_000_000, TotalBytes = 500_000_000_000, Percent = 83.5 }],
                Gpus = [new GpuUsage { Name = "NVIDIA GeForce RTX 5060 Laptop", UtilizationPercent = 4, TemperatureC = 44 }],
                Network = new NetworkThroughput { RxBytesPerSec = 640_000, TxBytesPerSec = 128_000, RxBytesTotal = 12_400_000_000, TxBytesTotal = 4_900_000_000 },
                Containers = [new ContainerSummary { Id = "c4", Name = "dev-caddy-gateway", Image = "caddy:2", State = "running", Status = "Up 3 days" }]
            },
            ["h-jp"] = new()
            {
                HostId = "h-jp", HostName = "gomami-jp", Reachable = true,
                ActiveEndpoint = new EndpointHit { Label = "Public", Address = "45.77.21.88", Port = 22, RttMs = 42 },
                System = new SystemInfo { OsName = "Debian 12 Bookworm", Arch = "x86_64", CpuCores = 4, UptimeSecs = 2_419_200 },
                CpuPercent = 11.2,
                Memory = new UsageBytes { UsedBytes = 2_300_000_000, TotalBytes = 4_200_000_000, Percent = 54.8 },
                Disks = [new DiskUsage { Mount = "/", UsedBytes = 32_000_000_000, TotalBytes = 50_000_000_000, Percent = 64.0 }],
                Network = new NetworkThroughput { RxBytesPerSec = 2_150_000, TxBytesPerSec = 1_890_000, RxBytesTotal = 89_500_000_000, TxBytesTotal = 71_300_000_000 },
                Containers = [new ContainerSummary { Id = "c5", Name = "trace-gateway", Image = "ghcr.io/portico/trace:1.4", State = "running", Status = "Up 18 days" }]
            },
            ["h-router"] = new()
            {
                HostId = "h-router", HostName = "mt6000-home", Reachable = false,
                Error = "host fingerprint mismatch for 'mt6000-home': expected SHA256:rNR2ZTQjX4R2iCpTxuESy1P5xAqZL16n95oQomXiTDw, got SHA256:wWi7W4SJS8mmb3ttlo2ITnA7YjgCzSldsvsZlLq4d00"
            },
            ["h-auth"] = new()
            {
                HostId = "h-auth", HostName = "mt6000-office", Reachable = false,
                AuthGuidance = new AuthFailureGuidance
                {
                    VaultLocked = false,
                    RemoteAllowsPassword = true,
                    TriedSources = ["已绑定凭证（~/.ssh/id_ed25519_mt6000）"],
                    Summary = "已绑定凭证（~/.ssh/id_ed25519_mt6000）被远端拒绝；请输入登录密码重新验证。"
                }
            }
        };

        var files = new List<RemoteFileEntry>
        {
            new() { Name = "crates", Path = "/srv/portico-prod/crates", IsDir = true, Permissions = "drwxr-xr-x", ModifiedAt = "2026-12-21T10:12:00Z" },
            new() { Name = "deploy", Path = "/srv/portico-prod/deploy", IsDir = true, Permissions = "drwxr-xr-x", ModifiedAt = "2026-12-20T18:30:00Z" },
            new() { Name = "docker-compose.yml", Path = "/srv/portico-prod/docker-compose.yml", Size = 4_812, Permissions = "-rw-r--r--", ModifiedAt = "2026-12-21T09:40:00Z" },
            new() { Name = "Caddyfile", Path = "/srv/portico-prod/Caddyfile", Size = 1_640, Permissions = "-rw-r--r--", ModifiedAt = "2026-12-19T14:22:00Z" },
            new() { Name = "porticod-release.tar.gz", Path = "/srv/portico-prod/porticod-release.tar.gz", Size = 8_942_120, Permissions = "-rw-r--r--", ModifiedAt = "2026-12-21T11:05:00Z" },
            new() { Name = "README.md", Path = "/srv/portico-prod/README.md", Size = 6_210, Permissions = "-rw-r--r--", ModifiedAt = "2026-12-18T08:15:00Z" }
        };

        var transfers = new List<TransferJob>
        {
            new() { Id = "tr1", Kind = "cross_host", Label = "porticod-release.tar.gz (5090 -> gomami-jp)", Status = "running", BytesTransferred = 6_420_000, TotalBytes = 8_942_120, SpeedBps = 28_400_000 }
        };

        var approvals = new List<ApprovalRecord>
        {
            new()
            {
                Id = "apr-101", HostName = "5090-gpu-lab", HostTier = "prod", Effect = "ask", RequiresTouchId = true,
                Command = "sudo systemctl restart docker && docker system prune -f",
                Risk = "high_risk", Reason = "Privilege escalation (sudo) + container state mutation",
                MatchedRule = "builtin:sudo-elevation",
                State = "pending", Source = "Antigravity MCP",
                CreatedAt = DateTimeOffset.UtcNow.ToString("O")
            },
            new()
            {
                Id = "apr-102", HostName = "gomami-jp", HostTier = "staging", Effect = "countdown_auto", CountdownSecs = 10,
                Command = "docker restart trace-gateway",
                Risk = "controlled", Reason = "STG L2 countdown auto-approve",
                State = "pending", Source = "Codex CLI",
                CreatedAt = DateTimeOffset.UtcNow.ToString("O")
            }
        };

        var activity = new AiActivitySnapshot
        {
            TotalCalls = 142,
            ActiveSessions =
            [
                new AiClientSession { SessionId = "s1", ClientName = "Antigravity", AgentKind = "antigravity", SessionLabel = "portico-ssh", Transport = "mcp-stdio", CallCount = 96 },
                new AiClientSession { SessionId = "s2", ClientName = "OpenAI Codex", AgentKind = "codex", SessionLabel = "gpu-lab", Transport = "mcp-stdio", CallCount = 46 }
            ],
            RecentEvents =
            [
                new AiActivityEvent { Id = "e1", SessionId = "s1", Source = "Antigravity", AgentKind = "antigravity", SessionLabel = "portico-ssh", Action = "ai.overview", Status = "ok", DurationMs = 38, ResultSummary = "3/4 online · 1 fingerprint notice" },
                new AiActivityEvent { Id = "e2", SessionId = "s1", Source = "Antigravity", AgentKind = "antigravity", SessionLabel = "portico-ssh", Task = "巡检 GPU 负载与容器健康", Action = "ai.inspect", Host = "5090-gpu-lab", Status = "ok", DurationMs = 21, ResultSummary = "RTX 5090 42% · 2/3 containers running" },
                new AiActivityEvent { Id = "e3", SessionId = "s2", Source = "OpenAI Codex", AgentKind = "codex", SessionLabel = "gpu-lab", Task = "调整 compose 内存上限", Action = "ai.fs_patch", Host = "5090-gpu-lab", Status = "ok", DurationMs = 64, ResultSummary = "Patched docker-compose.yml (+3/-1)" },
                new AiActivityEvent { Id = "e4", SessionId = "s2", Source = "OpenAI Codex", AgentKind = "codex", SessionLabel = "gpu-lab", Task = "重启 Docker 服务应用配置", Action = "ai.exec", Host = "5090-gpu-lab", Status = "pending_approval", DurationMs = 4, ResultSummary = "Intercepted sudo systemctl restart docker" }
            ]
        };

        var commands = new List<AtomicCommandItem>
        {
            new() { Id = "cmd1", Name = "gpu-health", Description = "Query GPU load, temperature & VRAM", RiskLevel = "read_only", CommandTemplate = "nvidia-smi --query-gpu=name,utilization.gpu,temperature.gpu,memory.used --format=csv" },
            new() { Id = "cmd2", Name = "docker-tail", Description = "Tail last 100 lines of a container", RiskLevel = "read_only", CommandTemplate = "docker logs --tail 100 {{container}}" },
            new() { Id = "cmd3", Name = "deploy-restart", Description = "Gracefully restart stack via docker compose", RiskLevel = "controlled", CommandTemplate = "docker compose -f {{file}} up -d --remove-orphans" }
        };

        var playbooks = new List<PlaybookItem>
        {
            new() { Id = "pb1", Name = "daily-gpu-audit", Description = "Check GPU thermal headroom, disk usage & unhealthy containers", Steps = [new() { CommandId = "cmd1" }, new() { CommandId = "cmd2" }] }
        };

        var policies = new List<PolicyRuleItem>
        {
            new() { Id = "pol1", Pattern = "ros2 topic pub", RiskLevel = "high_risk", Scope = PolicyScopeModel.ForTier("hardware"), Effect = "handover_only", Reason = "Physical actuator motion requires human supervision" },
            new() { Id = "pol2", Pattern = "systemctl stop", RiskLevel = "high_risk", Scope = PolicyScopeModel.ForHost("5090-gpu-lab"), Effect = "ask", Reason = "Production service stop guard" },
            new() { Id = "pol3", Pattern = "docker compose up", RiskLevel = "controlled", Scope = PolicyScopeModel.ForTag("edge"), Effect = "countdown_auto", Reason = "Edge stack deploy with countdown" }
        };

        var logs = new List<TelemetryLogEntryModel>
        {
            new() { Ts = "2026-12-23T06:45:10.120Z", Level = "info", Source = "windows-wpf", Category = "webview", Event = "webview2.initialized", DurationMs = 186, Detail = "runtime=131.0.2903.40" },
            new() { Ts = "2026-12-23T06:45:08.500Z", Level = "info", Source = "porticod", Category = "rpc", Event = "host.probe_all", DurationMs = 148, Detail = "3/4 online" },
            new() { Ts = "2026-12-23T06:44:52.004Z", Level = "warn", Source = "porticod", Category = "ssh", Event = "fingerprint_mismatch", Host = "mt6000-home", Detail = "Same LAN IP 192.168.8.1 different device" },
            new() { Ts = "2026-12-23T06:44:30.221Z", Level = "info", Source = "porticod", Category = "sftp", Event = "transfer.cross_host", Host = "5090-gpu-lab", DurationMs = 312, Detail = "Direct stream 28.4 MiB/s" },
            new() { Ts = "2026-12-23T06:44:12.089Z", Level = "info", Source = "windows-wpf", Category = "terminal", Event = "conpty.spawn", Host = "5090-gpu-lab", Detail = "session=a1b2c3d4 cols=120 rows=34" }
        };

        string dockerInspect = """
        {
          "container_id": "c1a2b3",
          "full_id": "c1a2b3d4e5f67890abcdef1234567890",
          "image": "vllm/vllm-openai:latest",
          "working_dir": "/workspace",
          "command": "python3 -m vllm.entrypoints.openai.api_server --model /models/Qwen3-32B",
          "compose_project": "llm-serving",
          "compose_dir": "/srv/portico-prod",
          "size_display": "1.24GB (virtual 14.8GB)",
          "restart_policy": "unless-stopped",
          "started_at": "2026-12-15T08:12:04Z",
          "gpu_memory_mb": 11240,
          "port_bindings": [
            { "host_ip": "127.0.0.1", "host_port": 8000, "container_port": "8000/tcp" }
          ],
          "mounts": [
            { "mount_type": "bind", "source": "/data/models", "destination": "/models", "read_write": false },
            { "mount_type": "volume", "source": "vllm-cache", "destination": "/root/.cache", "read_write": true }
          ],
          "network_endpoints": [
            { "network": "llm-serving_default", "ip_address": "172.22.0.4", "gateway": "172.22.0.1" }
          ]
        }
        """;

        var tunnelRules = new List<PortForwardRuleStatusModel>
        {
            new()
            {
                Rule = new PortForwardRuleModel
                {
                    Id = "r1", HostId = "h-5090", HostName = "5090-gpu-lab", Kind = "local",
                    Label = "vLLM API", BindAddress = "127.0.0.1", LocalPort = 8000, RemoteHost = "127.0.0.1", RemotePort = 8000, AutoStart = true
                },
                Active = true, ActiveConnections = 4, AccessUrl = "http://127.0.0.1:8000"
            },
            new()
            {
                Rule = new PortForwardRuleModel
                {
                    Id = "r2", HostId = "h-5090", HostName = "5090-gpu-lab", Kind = "dynamic_socks5",
                    Label = "实验室 SOCKS5 代理", BindAddress = "127.0.0.1", LocalPort = 1080, AutoStart = true
                },
                Active = true, ActiveConnections = 2, AccessUrl = "socks5h://127.0.0.1:1080"
            }
        };

        var tunnels = new List<TunnelInfo>
        {
            new() { Id = "tun-1", HostName = "5090-gpu-lab", LocalPort = 6006, RemoteHost = "127.0.0.1", RemotePort = 6006, TtlSecs = 1800 }
        };

        var ports = new List<ListeningPort>
        {
            new() { Proto = "tcp", BindAddress = "0.0.0.0", Port = 8000, Container = "vllm-inference", Pid = 4120 },
            new() { Proto = "tcp", BindAddress = "127.0.0.1", Port = 6006, Process = "tensorboard", Pid = 9812 },
            new() { Proto = "tcp", BindAddress = "0.0.0.0", Port = 443, Container = "caddy-proxy", Pid = 2210 }
        };

        var jitGrants = new List<JitGrantModel>
        {
            new()
            {
                Id = "jit-01",
                Scope = PolicyScopeModel.ForHost("5090-gpu-lab"),
                MaxRisk = "controlled",
                AllowedPaths = ["/home/dev/src/portico-linux"],
                Source = "Antigravity MCP",
                Reason = "15m deployment window",
                CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-3),
                ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(12),
                MaxWritesPerMin = 12
            }
        };

        var kbiChallenge = new KbiChallengeModel
        {
            ChallengeId = "kbi-01",
            HostName = "bastion-prod-hz",
            Username = "ops",
            Name = "Duo Two-Factor Authentication",
            Instructions = "Enter your 6-digit TOTP authenticator code to continue SSH login.",
            Prompts =
            [
                new KbiPromptModel { Prompt = "Verification code:", Echo = false }
            ],
            CreatedAt = DateTimeOffset.UtcNow,
            ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(90)
        };

        var services = new HostServicesReport
        {
            HostId = "h-5090",
            HostName = "5090-gpu-lab",
            Managers = ["systemd"],
            Platform = "linux",
            Summary = new HostServicesSummary { Total = 3, Running = 2, Starting = 0, Failed = 1, Stopped = 0, AutoStartEnabled = 3, AutoStartInactive = 1 },
            Services =
            [
                new HostServiceEntry { Name = "docker.service", Description = "Docker Application Container Engine", Manager = "systemd", Scope = "system", State = "running", AutoStart = true, AutoStartState = "enabled", Pid = 1482 },
                new HostServiceEntry { Name = "vllm-worker.service", Description = "vLLM Inference Serving Daemon", Manager = "systemd", Scope = "system", State = "running", AutoStart = true, AutoStartState = "enabled", Pid = 4120 },
                new HostServiceEntry { Name = "metrics-exporter.service", Description = "GPU Prometheus Exporter", Manager = "systemd", Scope = "system", State = "failed", AutoStart = true, AutoStartState = "enabled" }
            ]
        };

        return new QaFixture(hosts, snaps, files, transfers, approvals, activity, commands, playbooks, policies, logs, dockerInspect, tunnelRules, tunnels, ports, jitGrants, kbiChallenge, services);
    }
}
