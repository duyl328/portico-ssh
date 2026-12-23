using System.Text.Json;
using System.Text.Json.Nodes;
using Portico.Windows.Models;

namespace Portico.Windows.Services;

/// <summary>
/// Typed JSON-RPC client for Portico v3 security policy, JIT grants, KBI 2FA,
/// per-host sudo credentials, host service actions/inspect, and key enrollment.
/// </summary>
public sealed class SecurityPolicyService
{
    private readonly DaemonClient _daemon;

    public SecurityPolicyService(DaemonClient daemon)
    {
        _daemon = daemon;
    }

    // --- Host Security Policy & Transport Mode ---

    public async Task<HostItem> SetHostSecurityPolicyAsync(
        string hostQuery,
        string? tier = null,
        List<string>? allowedWritePaths = null,
        List<string>? denyPaths = null,
        bool? touchIdSudoEnabled = null,
        ulong? countdownSecs = null,
        bool clearCountdownSecs = false,
        CancellationToken ct = default)
    {
        // Use JsonObject so explicit `null` for `countdown_secs` is serialized
        // (PorticoJson.Options uses WhenWritingNull which would drop null properties in plain dictionaries).
        var payload = new JsonObject
        {
            ["host"] = hostQuery
        };
        if (tier is not null)
            payload["tier"] = HostTierHelper.Normalize(tier);
        if (allowedWritePaths is not null)
            payload["allowed_write_paths"] = JsonSerializer.SerializeToNode(allowedWritePaths, PorticoJson.Options);
        if (denyPaths is not null)
            payload["deny_paths"] = JsonSerializer.SerializeToNode(denyPaths, PorticoJson.Options);
        if (touchIdSudoEnabled is not null)
            payload["touch_id_sudo_enabled"] = touchIdSudoEnabled.Value;
        if (clearCountdownSecs)
            payload["countdown_secs"] = null;
        else if (countdownSecs is not null)
            payload["countdown_secs"] = countdownSecs.Value;

        return await _daemon.CallAsync<HostItem>("host.security_policy.set", payload, ct: ct);
    }

    public async Task<HostItem> UpdateHostTransportModeAsync(
        string hostQuery,
        TransportModeModel transportMode,
        CancellationToken ct = default)
    {
        if (transportMode.IsBastionShell)
        {
            string? err = HostSecurityValidator.ValidateBastionSteps(transportMode.Steps);
            if (err is not null)
                throw new InvalidOperationException(err);
        }

        return await _daemon.CallAsync<HostItem>(
            "host.update",
            new Dictionary<string, object?>
            {
                ["host"] = hostQuery,
                ["transport_mode"] = transportMode.ToRpcDictionary()
            },
            ct: ct);
    }

    // --- Per-Host Controlled Sudo Credentials ---

    public Task<SudoCredentialStatusModel> GetSudoCredentialStatusAsync(string hostQuery, CancellationToken ct = default) =>
        _daemon.CallAsync<SudoCredentialStatusModel>(
            "host.sudo_credential.status",
            new { host = hostQuery },
            ct: ct);

    public Task<SudoCredentialStatusModel> SetSudoCredentialAsync(string hostQuery, string password, CancellationToken ct = default) =>
        _daemon.CallAsync<SudoCredentialStatusModel>(
            "host.sudo_credential.set",
            new { host = hostQuery, password },
            ct: ct);

    public Task<JsonNode?> DeleteSudoCredentialAsync(string hostQuery, CancellationToken ct = default) =>
        _daemon.CallRawAsync(
            "host.sudo_credential.delete",
            new { host = hostQuery },
            ct: ct);

    // --- Scoped Policy Rules ---

    public Task<List<PolicyRuleItem>> ListPolicyRulesAsync(CancellationToken ct = default) =>
        _daemon.CallAsync<List<PolicyRuleItem>>("cmd.policy_list", ct: ct);

    public Task<PolicyRuleItem> AddScopedPolicyRuleAsync(
        string pattern,
        string riskLevel,
        string? reason,
        PolicyScopeModel scope,
        string? effect,
        CancellationToken ct = default)
    {
        var payload = new Dictionary<string, object?>
        {
            ["pattern"] = pattern.Trim(),
            ["risk_level"] = riskLevel,
            ["scope"] = scope.ToRpcDictionary()
        };
        if (!string.IsNullOrWhiteSpace(reason))
            payload["reason"] = reason.Trim();
        if (!string.IsNullOrWhiteSpace(effect))
            payload["effect"] = PolicyEffectHelper.Normalize(effect);

        return _daemon.CallAsync<PolicyRuleItem>("cmd.policy_add", payload, ct: ct);
    }

    public Task<JsonNode?> RemovePolicyRuleAsync(string ruleId, CancellationToken ct = default) =>
        _daemon.CallRawAsync("cmd.policy_remove", new { id = ruleId }, ct: ct);

    // --- Approvals, JIT & Watcher Heartbeat ---

    public Task<List<ApprovalRecord>> ListApprovalsAsync(bool onlyPending = false, CancellationToken ct = default) =>
        _daemon.CallAsync<List<ApprovalRecord>>("approval.list", new { only_pending = onlyPending }, ct: ct);

    public Task<ApprovalRecord> DecideApprovalAsync(string approvalId, bool approve, CancellationToken ct = default) =>
        _daemon.CallAsync<ApprovalRecord>("approval.decide", new { id = approvalId, approve }, ct: ct);

    public Task<ApprovalJitDecisionResult> DecideApprovalWithJitAsync(
        string approvalId,
        long ttlSecs = 900,
        PolicyScopeModel? scope = null,
        List<string>? allowedPaths = null,
        List<string>? commandPrefixes = null,
        uint? maxWritesPerMin = null,
        string? reason = null,
        CancellationToken ct = default)
    {
        var payload = new Dictionary<string, object?>
        {
            ["id"] = approvalId,
            ["approve"] = true,
            ["ttl_secs"] = ttlSecs
        };
        if (scope is not null) payload["scope"] = scope.ToRpcDictionary();
        if (allowedPaths is { Count: > 0 }) payload["allowed_paths"] = allowedPaths;
        if (commandPrefixes is { Count: > 0 }) payload["command_prefixes"] = commandPrefixes;
        if (maxWritesPerMin is not null) payload["max_writes_per_min"] = maxWritesPerMin.Value;
        if (!string.IsNullOrWhiteSpace(reason)) payload["reason"] = reason.Trim();

        return _daemon.CallAsync<ApprovalJitDecisionResult>("approval.decide_with_jit", payload, ct: ct);
    }

    public Task<ApprovalSudoPasswordResult> ApproveSudoWithPasswordAsync(
        string approvalId,
        string password,
        bool saveForSubsequentSudo,
        CancellationToken ct = default) =>
        _daemon.CallAsync<ApprovalSudoPasswordResult>(
            "approval.approve_sudo_password",
            new { id = approvalId, password, save_for_touch_id = saveForSubsequentSudo },
            ct: ct);

    public Task<JsonNode?> ApproveSudoWithStoredCredentialAsync(string approvalId, CancellationToken ct = default) =>
        _daemon.CallRawAsync(
            "approval.approve_sudo_touchid",
            new { id = approvalId, touch_id_verified = true },
            ct: ct);

    public Task<JsonNode?> HandoverApprovalAsync(string approvalId, CancellationToken ct = default) =>
        _daemon.CallRawAsync("approval.handover", new { id = approvalId }, ct: ct);

    public Task<WatcherHeartbeatResult> SendWatcherHeartbeatAsync(
        string watcherId,
        int pid,
        ulong ttlSecs = 15,
        CancellationToken ct = default) =>
        _daemon.CallAsync<WatcherHeartbeatResult>(
            "approval.watcher_heartbeat",
            new { watcher_id = watcherId, kind = "windows-app", pid, ttl_secs = ttlSecs },
            timeout: TimeSpan.FromSeconds(4),
            ct: ct);

    public Task<JsonNode?> UnregisterWatcherAsync(string watcherId, CancellationToken ct = default) =>
        _daemon.CallRawAsync(
            "approval.watcher_unregister",
            new { watcher_id = watcherId },
            timeout: TimeSpan.FromSeconds(2),
            ct: ct);

    public Task<WatcherStatusResponse> GetWatcherStatusAsync(CancellationToken ct = default) =>
        _daemon.CallAsync<WatcherStatusResponse>("approval.watcher_status", timeout: TimeSpan.FromSeconds(4), ct: ct);

    // --- JIT Grants ---

    public Task<List<JitGrantModel>> ListJitGrantsAsync(bool includeInactive = false, CancellationToken ct = default) =>
        _daemon.CallAsync<List<JitGrantModel>>("jit.list", new { include_inactive = includeInactive }, ct: ct);

    public Task<JsonNode?> RevokeJitGrantAsync(string grantId, CancellationToken ct = default) =>
        _daemon.CallRawAsync("jit.revoke", new { id = grantId }, ct: ct);

    public Task<JsonNode?> RevokeAllJitGrantsAsync(CancellationToken ct = default) =>
        _daemon.CallRawAsync("jit.revoke_all", ct: ct);

    // --- SSH Keyboard-Interactive (2FA / OTP) ---

    public Task<List<KbiChallengeModel>> ListKbiChallengesAsync(CancellationToken ct = default) =>
        _daemon.CallAsync<List<KbiChallengeModel>>("kbi.list", timeout: TimeSpan.FromSeconds(4), ct: ct);

    public Task<JsonNode?> RespondKbiChallengeAsync(string challengeId, List<string> responses, CancellationToken ct = default) =>
        _daemon.CallRawAsync(
            "kbi.respond",
            new { challenge_id = challengeId, responses, cancelled = false },
            timeout: TimeSpan.FromSeconds(8),
            ct: ct);

    public Task<JsonNode?> CancelKbiChallengeAsync(string challengeId, CancellationToken ct = default) =>
        _daemon.CallRawAsync(
            "kbi.cancel",
            new { challenge_id = challengeId },
            timeout: TimeSpan.FromSeconds(4),
            ct: ct);

    // --- Host Services Inspect & Lifecycle Actions ---

    public Task<ServiceInspectInfoModel> InspectHostServiceAsync(
        string hostQuery,
        string serviceName,
        string manager,
        string scope = "system",
        CancellationToken ct = default) =>
        _daemon.CallAsync<ServiceInspectInfoModel>(
            "host.service_inspect",
            new { host = hostQuery, service = serviceName, manager, scope },
            timeout: TimeSpan.FromSeconds(20),
            ct: ct);

    public Task<ServiceActionResultModel> RunHostServiceActionAsync(
        string hostQuery,
        string serviceName,
        string manager,
        string scope,
        string action,
        CancellationToken ct = default) =>
        _daemon.CallAsync<ServiceActionResultModel>(
            "host.service_action",
            new { host = hostQuery, service = serviceName, manager, scope, action },
            timeout: TimeSpan.FromSeconds(25),
            ct: ct);

    // --- Host Key Enrollment ---

    public Task<EnrollKeyResultModel> EnrollKeyOnHostAsync(
        string hostQuery,
        string password,
        string? keyName = null,
        bool trustNewFingerprint = false,
        CancellationToken ct = default)
    {
        var payload = new Dictionary<string, object?>
        {
            ["host"] = hostQuery,
            ["password"] = password,
            ["trust_new_fingerprint"] = trustNewFingerprint
        };
        if (!string.IsNullOrWhiteSpace(keyName))
            payload["key_name"] = keyName.Trim();

        return _daemon.CallAsync<EnrollKeyResultModel>(
            "host.enroll_key",
            payload,
            timeout: TimeSpan.FromSeconds(30),
            ct: ct);
    }
}
