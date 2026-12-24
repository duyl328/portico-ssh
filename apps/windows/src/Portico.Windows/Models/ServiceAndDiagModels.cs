using System.Text.Json.Serialization;

namespace Portico.Windows.Models;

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
