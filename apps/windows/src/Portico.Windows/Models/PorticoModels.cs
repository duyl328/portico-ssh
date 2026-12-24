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
