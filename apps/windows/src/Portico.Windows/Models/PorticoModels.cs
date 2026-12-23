using System.Text.Json;
using System.Text.Json.Serialization;

namespace Portico.Windows.Models;

public static class PorticoJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };
}

public sealed class DaemonStatus
{
    [JsonPropertyName("version")] public string Version { get; set; } = "";
    [JsonPropertyName("protocol_version")] public string ProtocolVersion { get; set; } = "";
    [JsonPropertyName("pid")] public long Pid { get; set; }
    [JsonPropertyName("socket_path")] public string SocketPath { get; set; } = "";
    [JsonPropertyName("data_dir")] public string DataDir { get; set; } = "";
    [JsonPropertyName("binary_path")] public string? BinaryPath { get; set; }
    [JsonPropertyName("host_count")] public int HostCount { get; set; }
    [JsonPropertyName("vault_initialized")] public bool VaultInitialized { get; set; }
    [JsonPropertyName("vault_unlocked")] public bool VaultUnlocked { get; set; }
    [JsonPropertyName("active_tunnels")] public int ActiveTunnels { get; set; }
    [JsonPropertyName("pending_approvals")] public int PendingApprovals { get; set; }
    [JsonPropertyName("active_async_jobs")] public int? ActiveAsyncJobs { get; set; }
    [JsonPropertyName("active_transfers")] public int? ActiveTransfers { get; set; }
    [JsonPropertyName("active_exec_calls")] public int? ActiveExecCalls { get; set; }
    [JsonPropertyName("capabilities")] public List<string> Capabilities { get; set; } = new();

    [JsonIgnore] public bool HasActiveBackgroundWork => (ActiveAsyncJobs ?? 0) > 0 || (ActiveTransfers ?? 0) > 0 || (ActiveExecCalls ?? 0) > 0;
}

public sealed class HostEndpoint
{
    [JsonPropertyName("id")] public string? Id { get; set; }
    [JsonPropertyName("label")] public string Label { get; set; } = "LAN";
    [JsonPropertyName("address")] public string Address { get; set; } = "";
    [JsonPropertyName("port")] public int Port { get; set; } = 22;
    [JsonPropertyName("priority")] public int Priority { get; set; }
    [JsonPropertyName("locked")] public bool Locked { get; set; }
}

public sealed class HostWorkspace
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("root")] public string Root { get; set; } = "";
    [JsonPropertyName("build_cmd")] public string? BuildCmd { get; set; }
    [JsonPropertyName("test_cmd")] public string? TestCmd { get; set; }
    [JsonPropertyName("env_bootstrap")] public string? EnvBootstrap { get; set; }
}

public sealed class HostProfile
{
    [JsonPropertyName("purpose")] public string? Purpose { get; set; }
    [JsonPropertyName("architecture")] public string? Architecture { get; set; }
    [JsonPropertyName("hardware")] public string? Hardware { get; set; }
    [JsonPropertyName("os_hint")] public string? OsHint { get; set; }
    [JsonPropertyName("work_dir")] public string? WorkDir { get; set; }
    [JsonPropertyName("key_services")] public List<string> KeyServices { get; set; } = new();
    [JsonPropertyName("notes")] public string? Notes { get; set; }
    [JsonPropertyName("cautions")] public List<string> Cautions { get; set; } = new();
    [JsonPropertyName("workspaces")] public List<HostWorkspace> Workspaces { get; set; } = new();
    [JsonPropertyName("dossier_updated_at")] public string? DossierUpdatedAt { get; set; }
    [JsonPropertyName("dossier_updated_by")] public string? DossierUpdatedBy { get; set; }
    [JsonPropertyName("human_locked_fields")] public List<string> HumanLockedFields { get; set; } = new();
}

public sealed class HostAuthRef
{
    [JsonPropertyName("type")] public string Type { get; set; } = "agent_or_default";
    [JsonPropertyName("secret_id")] public string? SecretId { get; set; }
    [JsonPropertyName("path")] public string? Path { get; set; }
}

public sealed class HostItem
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("alias")] public string? Alias { get; set; }
    [JsonPropertyName("group")] public string? Group { get; set; }
    [JsonPropertyName("tags")] public List<string> Tags { get; set; } = new();
    [JsonPropertyName("profile")] public HostProfile Profile { get; set; } = new();
    [JsonPropertyName("endpoints")] public List<HostEndpoint> Endpoints { get; set; } = new();
    [JsonPropertyName("username")] public string Username { get; set; } = "";
    [JsonPropertyName("auth")] public HostAuthRef? Auth { get; set; }
    [JsonPropertyName("proxy_jump")] public string? ProxyJump { get; set; }
    [JsonPropertyName("fingerprint")] public string? Fingerprint { get; set; }
    [JsonPropertyName("tier")] public string? Tier { get; set; }
    [JsonPropertyName("transport_mode")] public TransportModeModel? TransportMode { get; set; }
    [JsonPropertyName("security_policy")] public HostSecurityPolicyModel? SecurityPolicy { get; set; }

    [JsonIgnore] public string EffectiveTier => HostTierHelper.Normalize(Tier);
    [JsonIgnore] public TransportModeModel EffectiveTransportMode => TransportMode ?? new TransportModeModel();
    [JsonIgnore] public HostSecurityPolicyModel EffectiveSecurityPolicy => SecurityPolicy ?? new HostSecurityPolicyModel();
}

public sealed class EndpointHit
{
    [JsonPropertyName("endpoint_id")] public string? EndpointId { get; set; }
    [JsonPropertyName("label")] public string Label { get; set; } = "";
    [JsonPropertyName("address")] public string Address { get; set; } = "";
    [JsonPropertyName("port")] public int Port { get; set; } = 22;
    [JsonPropertyName("rtt_ms")] public int RttMs { get; set; }
}

public sealed class ConnectPlan
{
    [JsonPropertyName("host_id")] public string HostId { get; set; } = "";
    [JsonPropertyName("host_name")] public string HostName { get; set; } = "";
    [JsonPropertyName("username")] public string Username { get; set; } = "";
    [JsonPropertyName("endpoint")] public EndpointHit Endpoint { get; set; } = new();
    [JsonPropertyName("host_key_alias")] public string HostKeyAlias { get; set; } = "";
    [JsonPropertyName("agent_socket")] public string? AgentSocket { get; set; }
    [JsonPropertyName("askpass_token")] public string? AskpassToken { get; set; }
    [JsonPropertyName("identity_file")] public string? IdentityFile { get; set; }
    [JsonPropertyName("proxy_jump")] public string? ProxyJump { get; set; }
    [JsonPropertyName("ssh_args")] public List<string> SshArgs { get; set; } = new();
    [JsonPropertyName("tmux_session")] public string? TmuxSession { get; set; }
}

public sealed class UsageBytes
{
    private double? _percentOverride;
    [JsonPropertyName("used_bytes")] public ulong UsedBytes { get; set; }
    [JsonPropertyName("total_bytes")] public ulong TotalBytes { get; set; }
    [JsonPropertyName("percent")]
    public double Percent
    {
        get => _percentOverride ?? (TotalBytes > 0 ? UsedBytes * 100.0 / TotalBytes : 0.0);
        set => _percentOverride = value;
    }
}

public sealed class DiskUsage
{
    private double? _percentOverride;
    [JsonPropertyName("mount_point")] public string Mount { get; set; } = "";
    [JsonPropertyName("filesystem")] public string? Filesystem { get; set; }
    [JsonPropertyName("used_bytes")] public ulong UsedBytes { get; set; }
    [JsonPropertyName("total_bytes")] public ulong TotalBytes { get; set; }
    [JsonPropertyName("percent")]
    public double Percent
    {
        get => _percentOverride ?? (TotalBytes > 0 ? UsedBytes * 100.0 / TotalBytes : 0.0);
        set => _percentOverride = value;
    }
}

public sealed class GpuUsage
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("utilization_percent")] public double? UtilizationPercent { get; set; }
    [JsonPropertyName("temperature_celsius")] public double? TemperatureC { get; set; }
    [JsonPropertyName("memory_used_mb")] public ulong? MemoryUsedMb { get; set; }
    [JsonPropertyName("memory_total_mb")] public ulong? MemoryTotalMb { get; set; }
}

public sealed class NetworkThroughput
{
    [JsonPropertyName("rx_bytes_per_sec")] public double? RxBytesPerSec { get; set; }
    [JsonPropertyName("tx_bytes_per_sec")] public double? TxBytesPerSec { get; set; }
    [JsonPropertyName("rx_bytes_total")] public ulong RxBytesTotal { get; set; }
    [JsonPropertyName("tx_bytes_total")] public ulong TxBytesTotal { get; set; }
}

public sealed class AuthFailureGuidance
{
    [JsonPropertyName("tried_sources")] public List<string> TriedSources { get; set; } = new();
    [JsonPropertyName("vault_locked")] public bool VaultLocked { get; set; }
    [JsonPropertyName("vault_key_count")] public int VaultKeyCount { get; set; }
    [JsonPropertyName("local_key_count")] public int LocalKeyCount { get; set; }
    [JsonPropertyName("system_agent_available")] public bool SystemAgentAvailable { get; set; }
    [JsonPropertyName("one_password_agent_available")] public bool OnePasswordAgentAvailable { get; set; }
    [JsonPropertyName("one_password_key_matched")] public bool OnePasswordKeyMatched { get; set; }
    [JsonPropertyName("remote_allows_password")] public bool RemoteAllowsPassword { get; set; }
    [JsonPropertyName("recommended_action")] public string RecommendedAction { get; set; } = "";
    [JsonPropertyName("summary")] public string Summary { get; set; } = "";
}

public sealed class ContainerSummary
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("image")] public string Image { get; set; } = "";
    [JsonPropertyName("state")] public string State { get; set; } = "";
    [JsonPropertyName("status")] public string Status { get; set; } = "";
    [JsonPropertyName("ports")] public string? Ports { get; set; }
    [JsonPropertyName("cpu_percent")] public double? CpuPercent { get; set; }
    [JsonPropertyName("memory_usage")] public string? MemoryUsage { get; set; }
    [JsonPropertyName("memory_used_bytes")] public ulong? MemoryUsedBytes { get; set; }
    [JsonPropertyName("memory_limit_bytes")] public ulong? MemoryLimitBytes { get; set; }
    [JsonPropertyName("memory_percent")] public double? MemoryPercent { get; set; }
    [JsonPropertyName("net_io")] public string? NetIo { get; set; }
    [JsonPropertyName("block_io")] public string? BlockIo { get; set; }

    [JsonIgnore]
    public string? EffectiveMemoryDisplay =>
        !string.IsNullOrWhiteSpace(MemoryUsage)
            ? MemoryUsage
            : MemoryUsedBytes is not null
                ? DisplayFormatters.FormatBytes(MemoryUsedBytes)
                : null;
}

public sealed class ContainerMountModel
{
    [JsonPropertyName("mount_type")] public string MountType { get; set; } = "bind";
    [JsonPropertyName("source")] public string Source { get; set; } = "";
    [JsonPropertyName("destination")] public string Destination { get; set; } = "";
    [JsonPropertyName("read_write")] public bool ReadWrite { get; set; } = true;
}

public sealed class ContainerPortBindingModel
{
    [JsonPropertyName("host_ip")] public string HostIp { get; set; } = "";
    [JsonPropertyName("host_port")] public int HostPort { get; set; }
    [JsonPropertyName("container_port")] public string ContainerPort { get; set; } = "";
}

public sealed class ContainerNetworkEndpointModel
{
    [JsonPropertyName("network")] public string Network { get; set; } = "";
    [JsonPropertyName("ip_address")] public string IpAddress { get; set; } = "";
    [JsonPropertyName("gateway")] public string? Gateway { get; set; }
}

public sealed class ContainerInspectInfoModel
{
    [JsonPropertyName("container_id")] public string ContainerId { get; set; } = "";
    [JsonPropertyName("full_id")] public string? FullId { get; set; }
    [JsonPropertyName("image")] public string? Image { get; set; }
    [JsonPropertyName("working_dir")] public string? WorkingDir { get; set; }
    [JsonPropertyName("command")] public string? Command { get; set; }
    [JsonPropertyName("compose_project")] public string? ComposeProject { get; set; }
    [JsonPropertyName("compose_dir")] public string? ComposeDir { get; set; }
    [JsonPropertyName("size_display")] public string? SizeDisplay { get; set; }
    [JsonPropertyName("restart_policy")] public string? RestartPolicy { get; set; }
    [JsonPropertyName("started_at")] public string? StartedAt { get; set; }
    [JsonPropertyName("networks")] public List<string> Networks { get; set; } = new();
    [JsonPropertyName("network_endpoints")] public List<ContainerNetworkEndpointModel> NetworkEndpoints { get; set; } = new();
    [JsonPropertyName("mounts")] public List<ContainerMountModel> Mounts { get; set; } = new();
    [JsonPropertyName("port_bindings")] public List<ContainerPortBindingModel> PortBindings { get; set; } = new();
    [JsonPropertyName("gpu_memory_mb")] public ulong? GpuMemoryMb { get; set; }
}

public sealed class SystemInfo
{
    [JsonPropertyName("os_name")] public string? OsName { get; set; }
    [JsonPropertyName("kernel")] public string? Kernel { get; set; }
    [JsonPropertyName("arch")] public string? Arch { get; set; }
    [JsonPropertyName("hostname")] public string? Hostname { get; set; }
    [JsonPropertyName("cpu_model")] public string? CpuModel { get; set; }
    [JsonPropertyName("cpu_cores")] public int? CpuCores { get; set; }
    [JsonPropertyName("uptime_secs")] public long? UptimeSecs { get; set; }
}

public sealed class HostSnapshot
{
    [JsonPropertyName("host_id")] public string HostId { get; set; } = "";
    [JsonPropertyName("host_name")] public string HostName { get; set; } = "";
    [JsonPropertyName("reachable")] public bool Reachable { get; set; }
    [JsonPropertyName("active_endpoint")] public EndpointHit? ActiveEndpoint { get; set; }
    [JsonPropertyName("system_info")] public SystemInfo? System { get; set; }
    [JsonPropertyName("cpu_percent")] public double? CpuPercent { get; set; }
    [JsonPropertyName("memory")] public UsageBytes? Memory { get; set; }
    [JsonPropertyName("disks")] public List<DiskUsage> Disks { get; set; } = new();
    [JsonPropertyName("gpus")] public List<GpuUsage> Gpus { get; set; } = new();
    [JsonPropertyName("network")] public NetworkThroughput? Network { get; set; }
    [JsonPropertyName("containers")] public List<ContainerSummary> Containers { get; set; } = new();
    [JsonPropertyName("docker_error")] public string? DockerError { get; set; }
    [JsonPropertyName("error")] public string? Error { get; set; }
    [JsonPropertyName("auth_guidance")] public AuthFailureGuidance? AuthGuidance { get; set; }
    [JsonPropertyName("auto_bound_label")] public string? AutoBoundLabel { get; set; }
}

public sealed record FingerprintMismatchInfo(string Expected, string Actual)
{
    public static FingerprintMismatchInfo? Parse(string? error)
    {
        if (string.IsNullOrWhiteSpace(error))
            return null;
        if (!error.Contains("fingerprint mismatch", StringComparison.OrdinalIgnoreCase))
            return null;
        int expIdx = error.IndexOf("expected ", StringComparison.OrdinalIgnoreCase);
        if (expIdx < 0) return null;
        int expStart = expIdx + "expected ".Length;
        int gotIdx = error.IndexOf(", got ", expStart, StringComparison.OrdinalIgnoreCase);
        if (gotIdx < 0) return null;
        string expected = error[expStart..gotIdx].Trim();
        string actual = error[(gotIdx + ", got ".Length)..].Trim();
        return string.IsNullOrEmpty(expected) || string.IsNullOrEmpty(actual)
            ? null
            : new FingerprintMismatchInfo(expected, actual);
    }
}

public sealed class RemoteFileEntry
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("path")] public string Path { get; set; } = "";
    [JsonPropertyName("is_dir")] public bool IsDir { get; set; }
    [JsonPropertyName("is_symlink")] public bool IsSymlink { get; set; }
    [JsonPropertyName("symlink_target")] public string? SymlinkTarget { get; set; }
    [JsonPropertyName("size_bytes")] public ulong Size { get; set; }
    [JsonPropertyName("permissions")] public string? Permissions { get; set; }
    [JsonPropertyName("mode")] public uint? Mode { get; set; }
    [JsonPropertyName("modified_at")] public string? ModifiedAt { get; set; }
    [JsonPropertyName("owner")] public string? Owner { get; set; }
    [JsonPropertyName("group")] public string? Group { get; set; }
}

public sealed class SftpDirSizeResultModel
{
    [JsonPropertyName("host_id")] public string HostId { get; set; } = "";
    [JsonPropertyName("path")] public string Path { get; set; } = "";
    [JsonPropertyName("total_bytes")] public ulong TotalBytes { get; set; }
    [JsonPropertyName("file_count")] public ulong? FileCount { get; set; }
}

public sealed class TransferJob
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("kind")] public string Kind { get; set; } = "";
    [JsonPropertyName("direction")] public string? Direction { get; set; }
    [JsonPropertyName("file_name")] public string? FileName { get; set; }
    [JsonPropertyName("source_label")] public string? SourceLabel { get; set; }
    [JsonPropertyName("target_label")] public string? TargetLabel { get; set; }
    [JsonPropertyName("label")] public string Label { get; set; } = "";
    [JsonPropertyName("status")] public JsonElement? StatusRaw { get; set; }
    [JsonPropertyName("completed_bytes")] public ulong? CompletedBytes { get; set; }
    [JsonPropertyName("bytes_transferred")] public ulong BytesTransferred { get; set; }
    [JsonPropertyName("total_bytes")] public ulong TotalBytes { get; set; }
    [JsonPropertyName("speed_bytes_per_sec")] public double? SpeedBytesPerSec { get; set; }
    [JsonPropertyName("speed_bps")] public double? SpeedBps { get; set; }
    [JsonPropertyName("error")] public string? Error { get; set; }

    [JsonIgnore]
    public string Status
    {
        get
        {
            if (StatusRaw is { ValueKind: JsonValueKind.String } s)
                return s.GetString() ?? "";
            if (StatusRaw is { ValueKind: JsonValueKind.Object } obj && obj.TryGetProperty("state", out var st))
                return st.GetString() ?? "";
            return "";
        }
        set => StatusRaw = JsonSerializer.SerializeToElement(value);
    }

    [JsonIgnore]
    public string EffectiveLabel
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(Label)) return Label;
            string name = string.IsNullOrWhiteSpace(FileName) ? "传输任务" : FileName;
            if (!string.IsNullOrWhiteSpace(SourceLabel) && !string.IsNullOrWhiteSpace(TargetLabel))
                return $"{name} ({SourceLabel} → {TargetLabel})";
            return name;
        }
    }

    [JsonIgnore] public ulong EffectiveBytesTransferred => CompletedBytes ?? BytesTransferred;
    [JsonIgnore] public double? EffectiveSpeedBps => SpeedBytesPerSec ?? SpeedBps;

    [JsonIgnore]
    public string? EffectiveError
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(Error)) return Error;
            if (StatusRaw is { ValueKind: JsonValueKind.Object } obj && obj.TryGetProperty("message", out var msg))
                return msg.GetString();
            return null;
        }
    }
}

public sealed class BundledHelperInfo
{
    [JsonPropertyName("os")] public string Os { get; set; } = "";
    [JsonPropertyName("arch")] public string Arch { get; set; } = "";
    [JsonPropertyName("size_bytes")] public ulong SizeBytes { get; set; }
}

public sealed class ListeningPort
{
    [JsonPropertyName("proto")] public string Proto { get; set; } = "tcp";
    [JsonPropertyName("bind_address")] public string BindAddress { get; set; } = "";
    [JsonPropertyName("port")] public int Port { get; set; }
    [JsonPropertyName("process")] public string? Process { get; set; }
    [JsonPropertyName("pid")] public int? Pid { get; set; }
    [JsonPropertyName("container")] public string? Container { get; set; }
}

public sealed class TunnelInfo
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("host")] public string HostName { get; set; } = "";
    [JsonPropertyName("local_port")] public int LocalPort { get; set; }
    [JsonPropertyName("remote_host")] public string RemoteHost { get; set; } = "127.0.0.1";
    [JsonPropertyName("remote_port")] public int RemotePort { get; set; }
    [JsonPropertyName("ttl_secs")] public int? TtlSecs { get; set; }
    [JsonPropertyName("created_at")] public string? CreatedAt { get; set; }
}

public sealed class PortForwardRuleModel
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("host_id")] public string HostId { get; set; } = "";
    [JsonPropertyName("host_name")] public string HostName { get; set; } = "";
    [JsonPropertyName("kind")] public string Kind { get; set; } = "local";
    [JsonPropertyName("label")] public string Label { get; set; } = "";
    [JsonPropertyName("bind_address")] public string BindAddress { get; set; } = "127.0.0.1";
    [JsonPropertyName("local_port")] public int LocalPort { get; set; }
    [JsonPropertyName("remote_host")] public string RemoteHost { get; set; } = "127.0.0.1";
    [JsonPropertyName("remote_port")] public int RemotePort { get; set; }
    [JsonPropertyName("target_host_id")] public string? TargetHostId { get; set; }
    [JsonPropertyName("auto_start")] public bool AutoStart { get; set; } = true;
    [JsonPropertyName("created_at")] public string? CreatedAt { get; set; }

    [JsonIgnore]
    public string KindFlag => Kind switch
    {
        "remote" => "-R",
        "dynamic_socks5" => "-D",
        _ => "-L"
    };

    [JsonIgnore]
    public string KindLabel => Kind switch
    {
        "remote" => "远程暴露 (-R)",
        "dynamic_socks5" => "SOCKS5 (-D)",
        _ => "本地映射 (-L)"
    };

    [JsonIgnore]
    public string RouteDescription => Kind switch
    {
        "dynamic_socks5" => $"SOCKS5 {BindAddress}:{LocalPort} → {HostName}",
        "remote" => $"{HostName}:{RemotePort} ← {RemoteHost}:{LocalPort}",
        _ => $"{BindAddress}:{LocalPort} → {HostName} ({RemoteHost}:{RemotePort})"
    };
}

public sealed class PortForwardRuleStatusModel
{
    [JsonPropertyName("rule")] public PortForwardRuleModel Rule { get; set; } = new();
    [JsonPropertyName("active")] public bool Active { get; set; }
    [JsonPropertyName("active_connections")] public ulong ActiveConnections { get; set; }
    [JsonPropertyName("access_url")] public string AccessUrl { get; set; } = "";
    [JsonPropertyName("last_error")] public string? LastError { get; set; }
}

public sealed class ApprovalRecord
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("host_name")] public string HostName { get; set; } = "";
    [JsonPropertyName("command")] public string Command { get; set; } = "";
    [JsonPropertyName("risk")] public string Risk { get; set; } = "";
    [JsonPropertyName("reason")] public string Reason { get; set; } = "";
    [JsonPropertyName("state")] public string State { get; set; } = "";
    [JsonPropertyName("source")] public string? Source { get; set; }
    [JsonPropertyName("host_cautions")] public List<string> HostCautions { get; set; } = new();
    [JsonPropertyName("created_at")] public string? CreatedAt { get; set; }
    [JsonPropertyName("host_tier")] public string? HostTier { get; set; }
    [JsonPropertyName("effect")] public string? Effect { get; set; }
    [JsonPropertyName("countdown_secs")] public ulong? CountdownSecs { get; set; }
    [JsonPropertyName("matched_rule")] public string? MatchedRule { get; set; }
    [JsonPropertyName("requires_touch_id")] public bool RequiresTouchId { get; set; }

    [JsonIgnore] public string EffectiveHostTier => HostTierHelper.Normalize(HostTier);
    [JsonIgnore] public string EffectiveEffect => PolicyEffectHelper.Normalize(Effect);
    [JsonIgnore] public bool IsCountdownAuto => EffectiveEffect == PolicyEffectHelper.CountdownAuto && (CountdownSecs ?? 0) > 0;
    [JsonIgnore] public bool IsHandoverOnly => EffectiveEffect == PolicyEffectHelper.HandoverOnly;
    [JsonIgnore] public bool RequiresSudo => RequiresTouchId || SecurityCommandHelper.CommandRequiresSudo(Command);
    [JsonIgnore] public bool CanGrantJit =>
        !string.Equals(Risk, "high_risk", StringComparison.OrdinalIgnoreCase) &&
        !RequiresSudo &&
        EffectiveEffect != PolicyEffectHelper.HandoverOnly &&
        EffectiveEffect != PolicyEffectHelper.Deny &&
        EffectiveHostTier != HostTierHelper.ReadOnly;
}

public static class AiAgentIdentityHelper
{
    public static string NormalizeKind(string? raw)
    {
        var lower = (raw ?? "").Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(lower)) return "mcp";
        if (lower.Contains("antigravity") || lower == "agy" || lower.StartsWith("agy-")) return "antigravity";
        if (lower.Contains("codex")) return "codex";
        if (lower.Contains("claude")) return "claude-code";
        if (lower.Contains("cursor")) return "cursor";
        if (lower.Contains("gemini")) return "gemini-cli";
        if (lower.Contains("windsurf") || lower.Contains("codeium")) return "windsurf";
        if (lower.Contains("opencode")) return "opencode";
        if (lower.Contains("cline") || lower.Contains("roo")) return "cline";
        if (lower == "zed" || lower.StartsWith("zed-") || lower.Contains("zed-editor")) return "zed";
        if (lower is "cli" or "cli-ai" or "pssh" or "portico") return "cli";
        if (lower is "mcp" or "mcp-client" or "ai client") return "mcp";
        if (lower.Contains("macos") || lower.Contains("windows") || lower.Contains("linux-gtk")) return "portico-app";
        return lower;
    }

    public static string DisplayName(string kind, string? fallback)
    {
        return kind switch
        {
            "antigravity" => "Antigravity",
            "codex" => "Codex",
            "claude-code" => "Claude Code",
            "cursor" => "Cursor",
            "gemini-cli" => "Gemini CLI",
            "windsurf" => "Windsurf",
            "opencode" => "OpenCode",
            "cline" => "Cline",
            "zed" => "Zed",
            "portico-app" => "Portico App",
            "cli" => "CLI",
            "mcp" => string.IsNullOrWhiteSpace(fallback) || fallback.Equals("mcp", StringComparison.OrdinalIgnoreCase)
                ? "MCP"
                : fallback.Trim(),
            _ => string.IsNullOrWhiteSpace(fallback) ? kind : fallback.Trim(),
        };
    }

    public static string? ShortSessionTag(string? sessionLabel, string? sessionId)
    {
        if (!string.IsNullOrWhiteSpace(sessionLabel))
            return sessionLabel.Trim();
        if (!string.IsNullOrWhiteSpace(sessionId))
        {
            var trimmed = sessionId.Trim();
            var core = trimmed.StartsWith("ai_", StringComparison.Ordinal) ? trimmed[3..] : trimmed;
            var shortId = core.Length > 6 ? core[..6] : core;
            return string.IsNullOrEmpty(shortId) ? null : $"#{shortId}";
        }
        return null;
    }
}

public sealed class AiClientSession
{
    [JsonPropertyName("session_id")] public string SessionId { get; set; } = "";
    [JsonPropertyName("client_name")] public string ClientName { get; set; } = "";
    [JsonPropertyName("client_version")] public string? ClientVersion { get; set; }
    [JsonPropertyName("agent_kind")] public string? AgentKind { get; set; }
    [JsonPropertyName("session_label")] public string? SessionLabel { get; set; }
    [JsonPropertyName("cwd")] public string? Cwd { get; set; }
    [JsonPropertyName("transport")] public string Transport { get; set; } = "";
    [JsonPropertyName("last_host")] public string? LastHost { get; set; }
    [JsonPropertyName("call_count")] public ulong CallCount { get; set; }

    [JsonIgnore] public string ResolvedAgentKind => AiAgentIdentityHelper.NormalizeKind(string.IsNullOrWhiteSpace(AgentKind) ? ClientName : AgentKind);
    [JsonIgnore] public string AgentDisplayName => AiAgentIdentityHelper.DisplayName(ResolvedAgentKind, ClientName);
    [JsonIgnore] public string? ResolvedSessionTag => AiAgentIdentityHelper.ShortSessionTag(SessionLabel, SessionId);
}

public sealed class AiActivityEvent
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("timestamp")] public string Timestamp { get; set; } = "";
    [JsonPropertyName("session_id")] public string? SessionId { get; set; }
    [JsonPropertyName("source")] public string Source { get; set; } = "";
    [JsonPropertyName("agent_kind")] public string? AgentKind { get; set; }
    [JsonPropertyName("session_label")] public string? SessionLabel { get; set; }
    [JsonPropertyName("task")] public string? Task { get; set; }
    [JsonPropertyName("action")] public string Action { get; set; } = "";
    [JsonPropertyName("command")] public string Command { get; set; } = "";
    [JsonPropertyName("host")] public string? Host { get; set; }
    [JsonPropertyName("risk")] public string Risk { get; set; } = "";
    [JsonPropertyName("status")] public string Status { get; set; } = "";
    [JsonPropertyName("duration_ms")] public long? DurationMs { get; set; }
    [JsonPropertyName("result_summary")] public string? ResultSummary { get; set; }
    [JsonPropertyName("result_preview")] public string? ResultPreview { get; set; }
    [JsonPropertyName("output_ref")] public string? OutputRef { get; set; }

    [JsonIgnore] public string ResolvedAgentKind => AiAgentIdentityHelper.NormalizeKind(string.IsNullOrWhiteSpace(AgentKind) ? Source : AgentKind);
    [JsonIgnore] public string AgentDisplayName => AiAgentIdentityHelper.DisplayName(ResolvedAgentKind, Source);
    [JsonIgnore] public string? ResolvedSessionTag => AiAgentIdentityHelper.ShortSessionTag(SessionLabel, SessionId);
    [JsonIgnore] public string SessionGroupKey => !string.IsNullOrWhiteSpace(SessionId)
        ? $"sess:{SessionId.Trim()}"
        : !string.IsNullOrWhiteSpace(SessionLabel)
            ? $"agent:{ResolvedAgentKind}:{SessionLabel.Trim()}"
            : $"agent:{ResolvedAgentKind}";
}

public sealed class AiActivitySnapshot
{
    [JsonPropertyName("active_sessions")] public List<AiClientSession> ActiveSessions { get; set; } = new();
    [JsonPropertyName("recent_events")] public List<AiActivityEvent> RecentEvents { get; set; } = new();
    [JsonPropertyName("total_calls")] public ulong TotalCalls { get; set; }
}

public sealed class AtomicParamSpec
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("description")] public string? Description { get; set; }
    [JsonPropertyName("default_value")] public string? DefaultValue { get; set; }
    [JsonPropertyName("required")] public bool Required { get; set; }
}

public sealed class AtomicCommandItem
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("description")] public string Description { get; set; } = "";
    [JsonPropertyName("risk_level")] public string RiskLevel { get; set; } = "controlled";
    [JsonPropertyName("command_template")] public string CommandTemplate { get; set; } = "";
    [JsonPropertyName("params")] public List<AtomicParamSpec> Params { get; set; } = new();
    [JsonPropertyName("target_tags")] public List<string> TargetTags { get; set; } = new();
}

public sealed class InferredParamSpecItem
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("description")] public string Description { get; set; } = "";
    [JsonPropertyName("required")] public bool Required { get; set; } = true;
    [JsonPropertyName("default_value")] public string? DefaultValue { get; set; }
    [JsonPropertyName("sample_values")] public List<string> SampleValues { get; set; } = new();
}

public sealed class CommandSuggestionItem
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("skeleton_hash")] public string SkeletonHash { get; set; } = "";
    [JsonPropertyName("suggested_name")] public string SuggestedName { get; set; } = "";
    [JsonPropertyName("description")] public string Description { get; set; } = "";
    [JsonPropertyName("host_id")] public string? HostId { get; set; }
    [JsonPropertyName("host_name")] public string? HostName { get; set; }
    [JsonPropertyName("os_family")] public string OsFamily { get; set; } = "posix";
    [JsonPropertyName("workspace")] public string? Workspace { get; set; }
    [JsonPropertyName("skeleton_template")] public string SkeletonTemplate { get; set; } = "";
    [JsonPropertyName("inferred_params")] public List<InferredParamSpecItem> InferredParams { get; set; } = new();
    [JsonPropertyName("inferred_risk")] public string InferredRisk { get; set; } = "controlled";
    [JsonPropertyName("success_count")] public uint SuccessCount { get; set; }
    [JsonPropertyName("prevented_retries")] public uint PreventedRetries { get; set; }
    [JsonPropertyName("shell_friction_bonus")] public uint ShellFrictionBonus { get; set; }
    [JsonPropertyName("friction_score")] public uint FrictionScore { get; set; }
    [JsonPropertyName("sample_commands")] public List<string> SampleCommands { get; set; } = new();
    [JsonPropertyName("last_seen_at")] public string LastSeenAt { get; set; } = "";
    [JsonPropertyName("status")] public string Status { get; set; } = "pending";
    [JsonPropertyName("accepted_command_id")] public string? AcceptedCommandId { get; set; }

    [JsonIgnore]
    public string DisplayHost => string.IsNullOrWhiteSpace(HostName) ? OsFamily : HostName!;

    public static string ResolveCommandPurpose(string? command, string? explicitTask = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitTask))
            return explicitTask.Trim();
        var lower = (command ?? "").Trim().ToLowerInvariant();
        if (lower.Contains("nvidia-smi")) return "检查 NVIDIA GPU 负载、温度与显存";
        if (lower.Contains("docker compose up")) return "启动/更新 Docker Compose 服务";
        if (lower.Contains("docker compose restart")) return "重启 Docker Compose 服务";
        if (lower.Contains("docker ps")) return "查看 Docker 容器运行状态";
        if (lower.Contains("docker logs")) return "查看 Docker 容器日志";
        if (lower.Contains("systemctl restart")) return "重启 systemd 服务";
        if (lower.Contains("systemctl status")) return "查看 systemd 服务状态";
        if (lower.Contains("cargo test")) return "运行 Rust 单元测试";
        if (lower.Contains("cargo build")) return "编译 Rust 项目";
        if (lower.Contains("dotnet test")) return "编译并运行 .NET 测试";
        if (lower.Contains("dotnet build")) return "编译 .NET 项目";
        if (lower.Contains("swift test")) return "编译并运行 Swift 测试";
        if (lower.Contains("swift build")) return "编译 Swift 项目";
        if (lower.Contains("git status")) return "查看 Git 工作区状态";
        var tok = (command ?? "").Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "command";
        return $"执行远程命令（{tok}）";
    }

    [JsonIgnore]
    public string MetricsSummary => PreventedRetries > 0
        ? $"在 {DisplayHost} 成功 {SuccessCount} 次 · 曾重试 {PreventedRetries} 次"
        : $"在 {DisplayHost} 成功 {SuccessCount} 次";
}

public sealed class CommandSuggestionExportResult
{
    [JsonPropertyName("suggestion_id")] public string SuggestionId { get; set; } = "";
    [JsonPropertyName("shell")] public string Shell { get; set; } = "sh";
    [JsonPropertyName("filename")] public string Filename { get; set; } = "";
    [JsonPropertyName("script_content")] public string ScriptContent { get; set; } = "";
    [JsonPropertyName("atomic_command")] public AtomicCommandItem? AtomicCommand { get; set; }
}

public sealed class PlaybookStepItem
{
    [JsonPropertyName("command_id")] public string CommandId { get; set; } = "";
    [JsonPropertyName("stop_on_error")] public bool StopOnError { get; set; }
}

public sealed class PlaybookItem
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("description")] public string Description { get; set; } = "";
    [JsonPropertyName("steps")] public List<PlaybookStepItem> Steps { get; set; } = new();
}

public sealed class PolicyRuleItem
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("pattern")] public string Pattern { get; set; } = "";
    [JsonPropertyName("risk_level")] public string RiskLevel { get; set; } = "high_risk";
    [JsonPropertyName("reason")] public string? Reason { get; set; }
    [JsonPropertyName("scope")] public PolicyScopeModel? Scope { get; set; }
    [JsonPropertyName("effect")] public string? Effect { get; set; }

    [JsonIgnore] public PolicyScopeModel EffectiveScope => Scope ?? PolicyScopeModel.Global();
}

public sealed class NetworkPolicyModel
{
    [JsonPropertyName("probe_timeout_ms")] public ulong ProbeTimeoutMs { get; set; } = 1200;
    [JsonPropertyName("connect_timeout_secs")] public ulong ConnectTimeoutSecs { get; set; } = 10;
    [JsonPropertyName("keepalive_interval_secs")] public ulong KeepaliveIntervalSecs { get; set; } = 30;
    [JsonPropertyName("keepalive_count_max")] public uint KeepaliveCountMax { get; set; } = 3;
    [JsonPropertyName("persistent_terminal_tmux")] public bool PersistentTerminalTmux { get; set; } = false;
    [JsonPropertyName("tmux_idle_ttl_mins")] public ulong TmuxIdleTtlMins { get; set; } = 480;
}

public sealed class TelemetryConfigModel
{
    [JsonPropertyName("enabled")] public bool Enabled { get; set; } = true;
    [JsonPropertyName("verbose_logging")] public bool VerboseLogging { get; set; } = true;
    [JsonPropertyName("retention_days")] public int RetentionDays { get; set; } = 14;
}

public sealed class TelemetryLogEntryModel
{
    [JsonPropertyName("ts")] public string Ts { get; set; } = "";
    [JsonPropertyName("level")] public string Level { get; set; } = "info";
    [JsonPropertyName("category")] public string Category { get; set; } = "";
    [JsonPropertyName("event")] public string Event { get; set; } = "";
    [JsonPropertyName("duration_ms")] public long? DurationMs { get; set; }
    [JsonPropertyName("host")] public string? Host { get; set; }
    [JsonPropertyName("source")] public string? Source { get; set; }
    [JsonPropertyName("error_code")] public string? ErrorCode { get; set; }
    [JsonPropertyName("detail")] public string? Detail { get; set; }
}

public sealed class DiagExportResultModel
{
    [JsonPropertyName("output_path")] public string OutputPath { get; set; } = "";
    [JsonPropertyName("days_included")] public int DaysIncluded { get; set; }
    [JsonPropertyName("log_entries_included")] public int LogEntriesIncluded { get; set; }
    [JsonPropertyName("recent_errors_included")] public int RecentErrorsIncluded { get; set; }
    [JsonPropertyName("bytes_written")] public ulong BytesWritten { get; set; }
    [JsonPropertyName("files_included")] public int? FilesIncluded { get; set; }
    [JsonPropertyName("format")] public string? Format { get; set; }
    [JsonIgnore] public bool IsOfflineFallback { get; set; }
}

public sealed class DetectedAgentInfo
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("display_name")] public string DisplayName { get; set; } = "";
    [JsonPropertyName("detected")] public bool Detected { get; set; }
    [JsonPropertyName("base_dir")] public string BaseDir { get; set; } = "";
    [JsonPropertyName("skill_path")] public string SkillPath { get; set; } = "";
    [JsonPropertyName("skill_installed")] public bool SkillInstalled { get; set; }
    [JsonPropertyName("mcp_config_path")] public string? McpConfigPath { get; set; }
    [JsonPropertyName("mcp_installed")] public bool McpInstalled { get; set; }
}

public sealed class HostServiceEntry
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("description")] public string? Description { get; set; }
    [JsonPropertyName("manager")] public string Manager { get; set; } = "";
    [JsonPropertyName("scope")] public string Scope { get; set; } = "system";
    [JsonPropertyName("state")] public string State { get; set; } = "unknown";
    [JsonPropertyName("raw_state")] public string? RawState { get; set; }
    [JsonPropertyName("auto_start")] public bool AutoStart { get; set; }
    [JsonPropertyName("auto_start_state")] public string AutoStartState { get; set; } = "unknown";
    [JsonPropertyName("pid")] public uint? Pid { get; set; }
    [JsonPropertyName("command_or_path")] public string? CommandOrPath { get; set; }
    [JsonPropertyName("is_system")] public bool IsSystem { get; set; }

    [JsonIgnore] public bool IsRunning => State is "running" or "exited";
    [JsonIgnore] public bool IsStarting => State == "starting";
    [JsonIgnore] public bool IsFailed => State == "failed";
    [JsonIgnore] public bool IsStartingOrFailed => State is "starting" or "failed";
    [JsonIgnore] public bool IsActiveOrStarting => State is "starting" or "running" or "stopping" or "failed";
    [JsonIgnore] public bool IsAutoStartInactive => AutoStart && State is "stopped" or "failed";
    [JsonIgnore] public bool SupportsLifecycleActions =>
        Manager is "systemd" or "launchd" or "windows_service" or "openrc" or "sysvinit" or "procd" or "docker";

    [JsonIgnore]
    public string StateLabel => State switch
    {
        "starting" => "正在启动",
        "running" => "运行中",
        "exited" => "已执行",
        "stopping" => "停止中",
        "failed" => "启动失败",
        "stopped" => "已停止",
        _ => "未知"
    };

    [JsonIgnore]
    public string AutoStartLabel => AutoStartState switch
    {
        "enabled" => "开机自启",
        "enabled_runtime" => "临时自启",
        "static" => "静态依赖",
        "disabled" => "未自启",
        "masked" => "已屏蔽",
        "indirect" => "间接启动",
        "manual" => "手动",
        _ => AutoStart ? "开机自启" : "未知"
    };
}

public sealed class HostServicesSummary
{
    [JsonPropertyName("total")] public int Total { get; set; }
    [JsonPropertyName("running")] public int Running { get; set; }
    [JsonPropertyName("starting")] public int Starting { get; set; }
    [JsonPropertyName("failed")] public int Failed { get; set; }
    [JsonPropertyName("stopped")] public int Stopped { get; set; }
    [JsonPropertyName("auto_start_enabled")] public int AutoStartEnabled { get; set; }
    [JsonPropertyName("auto_start_inactive")] public int AutoStartInactive { get; set; }
}

public sealed class HostServicesReport
{
    [JsonPropertyName("host_id")] public string HostId { get; set; } = "";
    [JsonPropertyName("host_name")] public string HostName { get; set; } = "";
    [JsonPropertyName("managers")] public List<string> Managers { get; set; } = new();
    [JsonPropertyName("platform")] public string? Platform { get; set; }
    [JsonPropertyName("summary")] public HostServicesSummary Summary { get; set; } = new();
    [JsonPropertyName("services")] public List<HostServiceEntry> Services { get; set; } = new();
    [JsonPropertyName("warnings")] public List<string> Warnings { get; set; } = new();
    [JsonPropertyName("sampled_at")] public string SampledAt { get; set; } = "";

    public List<HostServiceEntry> Filter(string mode, bool includeSystem, string? query = null)
    {
        string q = (query ?? "").Trim().ToLowerInvariant();
        return Services.Where(svc =>
        {
            if (!includeSystem && svc.IsSystem && !svc.IsStartingOrFailed)
                return false;
            bool modeOk = mode switch
            {
                "active" => svc.IsActiveOrStarting,
                "starting" => svc.State is "starting" or "failed" or "stopping",
                "autostart" => svc.AutoStart,
                _ => true
            };
            if (!modeOk) return false;
            if (string.IsNullOrEmpty(q)) return true;
            return svc.Name.Contains(q, StringComparison.OrdinalIgnoreCase)
                || (svc.Description?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false)
                || svc.Manager.Contains(q, StringComparison.OrdinalIgnoreCase)
                || (svc.CommandOrPath?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false);
        }).ToList();
    }
}
