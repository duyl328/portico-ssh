using System.Text.Json.Serialization;

namespace Portico.Windows.Models;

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
