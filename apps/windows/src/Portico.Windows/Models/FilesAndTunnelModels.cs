using System.Text.Json;
using System.Text.Json.Serialization;

namespace Portico.Windows.Models;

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
