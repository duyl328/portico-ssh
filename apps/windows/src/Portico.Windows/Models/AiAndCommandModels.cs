using System.Text.Json.Serialization;

namespace Portico.Windows.Models;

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
