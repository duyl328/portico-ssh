using System.Text.Json.Serialization;

namespace Portico.Windows.Models;

public static class HostTierHelper
{
    public const string Dev = "dev";
    public const string Staging = "staging";
    public const string Prod = "prod";
    public const string Hardware = "hardware";
    public const string ReadOnly = "read_only";

    public static readonly string[] AllTiers = [Dev, Staging, Prod, Hardware, ReadOnly];

    public static string Normalize(string? raw)
    {
        return (raw ?? "").Trim().ToLowerInvariant() switch
        {
            "staging" or "stage" => Staging,
            "prod" or "production" => Prod,
            "hardware" or "hw" or "robot" => Hardware,
            "read_only" or "readonly" or "ro" => ReadOnly,
            _ => Dev
        };
    }

    public static string ShortBadge(string? tier) => Normalize(tier) switch
    {
        Staging => "STG",
        Prod => "PROD",
        Hardware => "HW",
        ReadOnly => "RO",
        _ => "DEV"
    };

    public static string DisplayName(string? tier) => Normalize(tier) switch
    {
        Staging => "平衡 STG",
        Prod => "严格 PROD",
        Hardware => "硬件 HW",
        ReadOnly => "只读 RO",
        _ => "宽松 DEV"
    };

    public static string PresetSubtitle(string? tier) => Normalize(tier) switch
    {
        Staging => "L2 倒计时放行 · L3 需审批",
        Prod => "L2/L3 均需人工审批",
        Hardware => "L2 需审批 · L3 强制移交终端",
        ReadOnly => "仅允许只读 · 禁止任何写入",
        _ => "L1/L2 自动放行 · L3 需审批"
    };

    public static (string L1, string L2, string L3) PermissionMatrix(string? tier, ulong? countdownSecs = null) => Normalize(tier) switch
    {
        Staging => ("自动放行", $"倒计时自动 ({countdownSecs ?? 8}s)", "弹窗审批"),
        Prod => ("自动放行", "弹窗审批", "弹窗审批"),
        Hardware => ("自动放行", "弹窗审批", "强制移交终端"),
        ReadOnly => ("自动放行", "拒绝写入", "拒绝高危"),
        _ => ("自动放行", "允许范围内自动", "弹窗审批")
    };
}

public static class PolicyEffectHelper
{
    public const string Allow = "allow";
    public const string CountdownAuto = "countdown_auto";
    public const string Ask = "ask";
    public const string HandoverOnly = "handover_only";
    public const string Deny = "deny";

    public static readonly string[] AllEffects = [Allow, CountdownAuto, Ask, HandoverOnly, Deny];

    public static string Normalize(string? raw)
    {
        return (raw ?? "").Trim().ToLowerInvariant() switch
        {
            "allow" => Allow,
            "countdown_auto" => CountdownAuto,
            "handover_only" => HandoverOnly,
            "deny" => Deny,
            _ => Ask
        };
    }

    public static string DisplayName(string? effect) => Normalize(effect) switch
    {
        Allow => "自动放行",
        CountdownAuto => "倒计时放行",
        HandoverOnly => "强制移交终端",
        Deny => "拒绝执行",
        _ => "弹窗审批"
    };
}

public static class SecurityCommandHelper
{
    public static bool CommandRequiresSudo(string? command)
    {
        if (string.IsNullOrWhiteSpace(command)) return false;
        string trimmed = command.TrimStart();
        return trimmed.StartsWith("sudo ", StringComparison.Ordinal) ||
               trimmed.Equals("sudo", StringComparison.Ordinal) ||
               command.Contains(" sudo ", StringComparison.Ordinal) ||
               command.Contains(";sudo ", StringComparison.Ordinal) ||
               command.Contains("&& sudo ", StringComparison.Ordinal) ||
               command.Contains("| sudo ", StringComparison.Ordinal);
    }

    /// <summary>
    /// Extracts a concise command prefix for Learn-from-Popup rules (e.g. "systemctl restart").
    /// </summary>
    public static string SuggestCommandPattern(string? command)
    {
        if (string.IsNullOrWhiteSpace(command)) return "";
        var parts = command.Trim().Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return "";
        if (parts.Length == 1) return parts[0];
        // Skip leading env assignments or sudo
        int idx = 0;
        while (idx < parts.Length && (parts[idx].Contains('=') || parts[idx] == "sudo"))
            idx++;
        if (idx >= parts.Length) return parts[0];
        if (idx + 1 < parts.Length && !parts[idx + 1].StartsWith('-') && !parts[idx + 1].StartsWith('/'))
            return $"{parts[idx]} {parts[idx + 1]}";
        return parts[idx];
    }
}

public sealed class BastionStepModel
{
    [JsonPropertyName("expect")] public string Expect { get; set; } = "";
    [JsonPropertyName("send")] public string Send { get; set; } = "";
    [JsonPropertyName("send_newline")] public bool SendNewline { get; set; } = true;
    [JsonPropertyName("timeout_ms")] public ulong TimeoutMs { get; set; } = 10000;

    public BastionStepModel Clone() => new()
    {
        Expect = Expect,
        Send = Send,
        SendNewline = SendNewline,
        TimeoutMs = TimeoutMs
    };
}

public sealed class TransportModeModel
{
    [JsonPropertyName("type")] public string Type { get; set; } = "exec";
    [JsonPropertyName("steps")] public List<BastionStepModel>? Steps { get; set; }
    [JsonPropertyName("ready_prompt")] public string? ReadyPrompt { get; set; }

    [JsonIgnore] public bool IsBastionShell => string.Equals(Type, "bastion_shell", StringComparison.OrdinalIgnoreCase);

    public static TransportModeModel Exec() => new() { Type = "exec" };

    public static TransportModeModel BastionShell(List<BastionStepModel> steps, string? readyPrompt = null) => new()
    {
        Type = "bastion_shell",
        Steps = steps,
        ReadyPrompt = string.IsNullOrWhiteSpace(readyPrompt) ? null : readyPrompt.Trim()
    };

    public Dictionary<string, object?> ToRpcDictionary()
    {
        if (!IsBastionShell)
            return new Dictionary<string, object?> { ["type"] = "exec" };

        var dict = new Dictionary<string, object?>
        {
            ["type"] = "bastion_shell",
            ["steps"] = Steps ?? new List<BastionStepModel>()
        };
        if (!string.IsNullOrWhiteSpace(ReadyPrompt))
            dict["ready_prompt"] = ReadyPrompt.Trim();
        return dict;
    }
}

public sealed class HostSecurityPolicyModel
{
    [JsonPropertyName("allowed_write_paths")] public List<string> AllowedWritePaths { get; set; } = new();
    [JsonPropertyName("deny_paths")] public List<string> DenyPaths { get; set; } = new();
    [JsonPropertyName("touch_id_sudo_enabled")] public bool TouchIdSudoEnabled { get; set; }
    [JsonPropertyName("countdown_secs")] public ulong? CountdownSecs { get; set; }

    public HostSecurityPolicyModel Clone() => new()
    {
        AllowedWritePaths = [.. AllowedWritePaths],
        DenyPaths = [.. DenyPaths],
        TouchIdSudoEnabled = TouchIdSudoEnabled,
        CountdownSecs = CountdownSecs
    };
}

public sealed class PolicyScopeModel
{
    [JsonPropertyName("type")] public string Type { get; set; } = "global";
    [JsonPropertyName("tier")] public string? Tier { get; set; }
    [JsonPropertyName("group")] public string? Group { get; set; }
    [JsonPropertyName("tag")] public string? Tag { get; set; }
    [JsonPropertyName("host")] public string? Host { get; set; }

    public static PolicyScopeModel Global() => new() { Type = "global" };
    public static PolicyScopeModel ForTier(string tier) => new() { Type = "tier", Tier = HostTierHelper.Normalize(tier) };
    public static PolicyScopeModel ForGroup(string group) => new() { Type = "group", Group = group.Trim() };
    public static PolicyScopeModel ForTag(string tag) => new() { Type = "tag", Tag = tag.Trim() };
    public static PolicyScopeModel ForHost(string host) => new() { Type = "host", Host = host.Trim() };

    public int Specificity => (Type ?? "global").ToLowerInvariant() switch
    {
        "tier" => 1,
        "group" => 2,
        "tag" => 3,
        "host" => 4,
        _ => 0
    };

    public string DisplayLabel => (Type ?? "global").ToLowerInvariant() switch
    {
        "tier" => $"分级: {HostTierHelper.ShortBadge(Tier)}",
        "group" => $"分组: {Group}",
        "tag" => $"标签: #{Tag}",
        "host" => $"主机: {Host}",
        _ => "全局"
    };

    public bool MatchesHost(HostItem host)
    {
        return (Type ?? "global").ToLowerInvariant() switch
        {
            "global" => true,
            "tier" => string.Equals(HostTierHelper.Normalize(Tier), host.EffectiveTier, StringComparison.OrdinalIgnoreCase),
            "group" => !string.IsNullOrWhiteSpace(Group) && string.Equals(Group.Trim(), host.Group?.Trim(), StringComparison.OrdinalIgnoreCase),
            "tag" => !string.IsNullOrWhiteSpace(Tag) && host.Tags.Any(t => string.Equals(t.Trim(), Tag.Trim(), StringComparison.OrdinalIgnoreCase)),
            "host" => !string.IsNullOrWhiteSpace(Host) &&
                      (string.Equals(Host.Trim(), host.Name, StringComparison.OrdinalIgnoreCase) ||
                       string.Equals(Host.Trim(), host.Id, StringComparison.OrdinalIgnoreCase) ||
                       string.Equals(Host.Trim(), host.Alias, StringComparison.OrdinalIgnoreCase)),
            _ => false
        };
    }

    public Dictionary<string, object?> ToRpcDictionary() => (Type ?? "global").ToLowerInvariant() switch
    {
        "tier" => new() { ["type"] = "tier", ["tier"] = HostTierHelper.Normalize(Tier) },
        "group" => new() { ["type"] = "group", ["group"] = Group ?? "" },
        "tag" => new() { ["type"] = "tag", ["tag"] = Tag ?? "" },
        "host" => new() { ["type"] = "host", ["host"] = Host ?? "" },
        _ => new() { ["type"] = "global" }
    };
}

public sealed class JitGrantModel
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("scope")] public PolicyScopeModel Scope { get; set; } = PolicyScopeModel.Global();
    [JsonPropertyName("max_risk")] public string MaxRisk { get; set; } = "controlled";
    [JsonPropertyName("allowed_paths")] public List<string> AllowedPaths { get; set; } = new();
    [JsonPropertyName("source")] public string? Source { get; set; }
    [JsonPropertyName("reason")] public string? Reason { get; set; }
    [JsonPropertyName("created_at")] public DateTimeOffset CreatedAt { get; set; }
    [JsonPropertyName("expires_at")] public DateTimeOffset ExpiresAt { get; set; }
    [JsonPropertyName("revoked_at")] public DateTimeOffset? RevokedAt { get; set; }
    [JsonPropertyName("max_writes_per_min")] public uint MaxWritesPerMin { get; set; } = 12;

    [JsonIgnore] public bool IsActive => RevokedAt is null && ExpiresAt > DateTimeOffset.UtcNow;

    [JsonIgnore]
    public TimeSpan Remaining => ExpiresAt > DateTimeOffset.UtcNow ? ExpiresAt - DateTimeOffset.UtcNow : TimeSpan.Zero;

    [JsonIgnore]
    public string RemainingText
    {
        get
        {
            var r = Remaining;
            if (r <= TimeSpan.Zero) return "已过期";
            if (r.TotalMinutes >= 1) return $"剩余 {(int)r.TotalMinutes}m {r.Seconds:D2}s";
            return $"剩余 {r.Seconds}s";
        }
    }
}

public sealed class KbiPromptModel
{
    [JsonPropertyName("prompt")] public string Prompt { get; set; } = "";
    [JsonPropertyName("echo")] public bool Echo { get; set; }
}

public sealed class KbiChallengeModel
{
    [JsonPropertyName("challenge_id")] public string ChallengeId { get; set; } = "";
    [JsonPropertyName("host_name")] public string HostName { get; set; } = "";
    [JsonPropertyName("username")] public string Username { get; set; } = "";
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("instructions")] public string Instructions { get; set; } = "";
    [JsonPropertyName("prompts")] public List<KbiPromptModel> Prompts { get; set; } = new();
    [JsonPropertyName("created_at")] public DateTimeOffset CreatedAt { get; set; }
    [JsonPropertyName("expires_at")] public DateTimeOffset ExpiresAt { get; set; }

    [JsonIgnore]
    public TimeSpan Remaining => ExpiresAt > DateTimeOffset.UtcNow ? ExpiresAt - DateTimeOffset.UtcNow : TimeSpan.Zero;
}

public sealed class SudoCredentialStatusModel
{
    [JsonPropertyName("host_id")] public string HostId { get; set; } = "";
    [JsonPropertyName("host_name")] public string HostName { get; set; } = "";
    [JsonPropertyName("touch_id_sudo_enabled")] public bool TouchIdSudoEnabled { get; set; }
    [JsonPropertyName("has_stored_password")] public bool HasStoredPassword { get; set; }
}

public sealed class ApprovalJitDecisionResult
{
    [JsonPropertyName("approval")] public ApprovalRecord Approval { get; set; } = new();
    [JsonPropertyName("jit_grant")] public JitGrantModel? JitGrant { get; set; }
}

public sealed class ApprovalSudoPasswordResult
{
    [JsonPropertyName("approval")] public ApprovalRecord Approval { get; set; } = new();
    [JsonPropertyName("saved_for_touch_id")] public bool SavedForTouchId { get; set; }
    [JsonPropertyName("touch_id_sudo_enabled")] public bool TouchIdSudoEnabled { get; set; }
}

public sealed class WatcherHeartbeatResult
{
    [JsonPropertyName("ok")] public bool Ok { get; set; }
    [JsonPropertyName("watcher_id")] public string WatcherId { get; set; } = "";
    [JsonPropertyName("active_watchers")] public int ActiveWatchers { get; set; }
}

public sealed class WatcherStatusResponse
{
    [JsonPropertyName("active_watchers")] public int ActiveWatchers { get; set; }
}

public sealed class ServiceInspectInfoModel
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("manager")] public string Manager { get; set; } = "";
    [JsonPropertyName("scope")] public string Scope { get; set; } = "system";
    [JsonPropertyName("load_state")] public string? LoadState { get; set; }
    [JsonPropertyName("active_state")] public string? ActiveState { get; set; }
    [JsonPropertyName("sub_state")] public string? SubState { get; set; }
    [JsonPropertyName("active_enter_timestamp")] public string? ActiveEnterTimestamp { get; set; }
    [JsonPropertyName("exec_start")] public string? ExecStart { get; set; }
    [JsonPropertyName("working_dir")] public string? WorkingDir { get; set; }
    [JsonPropertyName("unit_file_path")] public string? UnitFilePath { get; set; }
    [JsonPropertyName("main_pid")] public uint? MainPid { get; set; }
    [JsonPropertyName("memory_bytes")] public ulong? MemoryBytes { get; set; }
    [JsonPropertyName("tasks_current")] public ulong? TasksCurrent { get; set; }
    [JsonPropertyName("exit_code")] public string? ExitCode { get; set; }
    [JsonPropertyName("startup_duration_ms")] public ulong? StartupDurationMs { get; set; }
    [JsonPropertyName("unit_file_content")] public string? UnitFileContent { get; set; }
    [JsonPropertyName("recent_errors")] public List<string> RecentErrors { get; set; } = new();
    [JsonPropertyName("listening_ports")] public List<ushort> ListeningPorts { get; set; } = new();
}

public sealed class ServiceActionResultModel
{
    [JsonPropertyName("ok")] public bool Ok { get; set; }
    [JsonPropertyName("service")] public string Service { get; set; } = "";
    [JsonPropertyName("manager")] public string Manager { get; set; } = "";
    [JsonPropertyName("action")] public string Action { get; set; } = "";
    [JsonPropertyName("requires_privilege")] public bool RequiresPrivilege { get; set; }
    [JsonPropertyName("suggested_terminal_command")] public string? SuggestedTerminalCommand { get; set; }
    [JsonPropertyName("message")] public string Message { get; set; } = "";
}

public sealed class EnrollKeyResultModel
{
    [JsonPropertyName("host_id")] public string HostId { get; set; } = "";
    [JsonPropertyName("host_name")] public string HostName { get; set; } = "";
    [JsonPropertyName("secret_id")] public string SecretId { get; set; } = "";
    [JsonPropertyName("secret_name")] public string SecretName { get; set; } = "";
    [JsonPropertyName("public_key")] public string PublicKey { get; set; } = "";
    [JsonPropertyName("host_fingerprint")] public string HostFingerprint { get; set; } = "";
    [JsonPropertyName("verified")] public bool Verified { get; set; }
}

public static class HostSecurityValidator
{
    public const int MaxBastionSteps = 20;
    public const ulong MinCountdownSecs = 1;
    public const ulong MaxCountdownSecs = 60;

    private static readonly string[] ForbiddenSecretHints =
    [
        "password", "passwd", "passphrase", "otp", "totp", "mfa", "2fa", "token", "secret", "验证码", "密码", "口令"
    ];

    public static string? ValidateCountdownSeconds(ulong? seconds)
    {
        if (seconds is null) return null;
        if (seconds < MinCountdownSecs || seconds > MaxCountdownSecs)
            return $"倒计时秒数必须在 {MinCountdownSecs} 到 {MaxCountdownSecs} 秒之间。";
        return null;
    }

    public static string? ValidateBastionSteps(IReadOnlyList<BastionStepModel>? steps)
    {
        if (steps is null || steps.Count == 0)
            return "堡垒机模式至少需要配置 1 个交互菜单步骤。";
        if (steps.Count > MaxBastionSteps)
            return $"堡垒机步骤数不能超过 {MaxBastionSteps} 步。";

        for (int i = 0; i < steps.Count; i++)
        {
            var step = steps[i];
            if (string.IsNullOrWhiteSpace(step.Expect))
                return $"第 {i + 1} 步缺少匹配提示文本（Expect）。";
            if (string.IsNullOrWhiteSpace(step.Send))
                return $"第 {i + 1} 步缺少发送内容（Send）。";
            if (step.TimeoutMs < 500 || step.TimeoutMs > 120000)
                return $"第 {i + 1} 步超时应在 500ms ~ 120000ms 之间。";

            string expectLower = step.Expect.ToLowerInvariant();
            string sendLower = step.Send.ToLowerInvariant();
            foreach (var hint in ForbiddenSecretHints)
            {
                if (expectLower.Contains(hint, StringComparison.OrdinalIgnoreCase) ||
                    sendLower.Contains(hint, StringComparison.OrdinalIgnoreCase))
                {
                    return $"第 {i + 1} 步疑似包含明文凭据关键词“{hint}”：堡垒机步骤严禁填写密码或 OTP，请走 Vault 或 KBI 2FA 弹窗。";
                }
            }
        }
        return null;
    }
}
