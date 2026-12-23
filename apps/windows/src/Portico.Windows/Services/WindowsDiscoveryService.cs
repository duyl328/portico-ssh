using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;

namespace Portico.Windows.Services;

public sealed class OnePasswordKeyItem
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string VaultName { get; set; } = "";
    public string KeyType { get; set; } = "";
    public string? PublicKey { get; set; }
    public string? Fingerprint { get; set; }
}

/// <summary>
/// Windows local environment discovery for 1Password CLI (`op.exe`) and zero-disk SSH key reads.
/// </summary>
public static class WindowsDiscoveryService
{
    public static string? FindOpCliPath()
    {
        // 1. Check PATH first
        string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (string rawDir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            string dir = rawDir.Trim().Trim('"');
            if (string.IsNullOrEmpty(dir)) continue;
            string exeCandidate = Path.Combine(dir, "op.exe");
            if (File.Exists(exeCandidate))
                return exeCandidate;
            string plainCandidate = Path.Combine(dir, "op");
            if (File.Exists(plainCandidate))
                return plainCandidate;
        }

        // 2. Known Windows installation locations
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);

        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(localAppData))
        {
            candidates.Add(Path.Combine(localAppData, "Microsoft", "WinGet", "Links", "op.exe"));
            candidates.Add(Path.Combine(localAppData, "1Password", "app", "8", "op.exe"));
        }
        if (!string.IsNullOrWhiteSpace(programFiles))
            candidates.Add(Path.Combine(programFiles, "1Password CLI", "op.exe"));
        if (!string.IsNullOrWhiteSpace(programFilesX86))
            candidates.Add(Path.Combine(programFilesX86, "1Password CLI", "op.exe"));

        foreach (string candidate in candidates)
        {
            if (File.Exists(candidate))
                return candidate;
        }

        return null;
    }

    public static async Task<(bool Available, string? Path, string? VersionOrError)> CheckOpCliAsync(CancellationToken ct = default)
    {
        string? opPath = FindOpCliPath();
        if (string.IsNullOrWhiteSpace(opPath))
            return (false, null, "未检测到 1Password CLI（op.exe）");

        try
        {
            var (exitCode, stdout, stderr) = await RunOpProcessAsync(opPath, ["--version"], TimeSpan.FromSeconds(10), ct);
            if (exitCode == 0)
            {
                string ver = stdout.Trim();
                return (true, opPath, string.IsNullOrEmpty(ver) ? "已就绪" : ver);
            }

            string err = string.IsNullOrWhiteSpace(stderr) ? $"op --version 退出码 {exitCode}" : stderr.Trim();
            return (false, opPath, err);
        }
        catch (Exception ex)
        {
            return (false, opPath, ex.Message);
        }
    }

    public static async Task<List<OnePasswordKeyItem>> ListOnePasswordSshKeysAsync(string opPath, CancellationToken ct = default)
    {
        var (exitCode, stdout, stderr) = await RunOpProcessAsync(
            opPath,
            ["item", "list", "--categories", "SSH Key", "--format", "json"],
            TimeSpan.FromSeconds(30),
            ct);

        if (exitCode != 0)
        {
            string err = string.IsNullOrWhiteSpace(stderr)
                ? "1Password CLI 调用失败，请确认 1Password 桌面端已解锁并启用「与 1Password CLI 集成」。"
                : stderr.Trim();
            throw new InvalidOperationException(err);
        }

        if (string.IsNullOrWhiteSpace(stdout))
            return new List<OnePasswordKeyItem>();

        var result = new List<OnePasswordKeyItem>();
        using var doc = JsonDocument.Parse(stdout);
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
            return result;

        foreach (var el in doc.RootElement.EnumerateArray())
        {
            string id = TryGetString(el, "id") ?? "";
            if (string.IsNullOrWhiteSpace(id)) continue;

            string title = TryGetString(el, "title") ?? "未命名 SSH 密钥";
            string vaultName = "";
            if (el.TryGetProperty("vault", out var vaultEl) && vaultEl.ValueKind == JsonValueKind.Object)
                vaultName = TryGetString(vaultEl, "name") ?? "";

            string? additionalInfo = TryGetString(el, "additional_information");
            string keyType = "";
            string? fingerprint = null;
            if (!string.IsNullOrWhiteSpace(additionalInfo))
            {
                if (additionalInfo.StartsWith("SHA256:", StringComparison.OrdinalIgnoreCase))
                    fingerprint = additionalInfo;
                else
                    keyType = additionalInfo;
            }

            string? pubKey = null;
            if (el.TryGetProperty("fields", out var fieldsEl) && fieldsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var field in fieldsEl.EnumerateArray())
                {
                    string fid = (TryGetString(field, "id") ?? "").ToLowerInvariant();
                    string flabel = (TryGetString(field, "label") ?? "").ToLowerInvariant();
                    string? fval = TryGetString(field, "value");
                    if (string.IsNullOrWhiteSpace(fval)) continue;

                    if (pubKey is null && (fid == "public_key" || flabel == "public key"))
                        pubKey = fval.Trim();
                    else if (fingerprint is null && (fid == "fingerprint" || flabel == "fingerprint"))
                        fingerprint = fval.Trim();
                    else if (string.IsNullOrEmpty(keyType) && (fid == "key_type" || flabel == "key type"))
                        keyType = fval.Trim();
                }
            }

            result.Add(new OnePasswordKeyItem
            {
                Id = id,
                Title = title,
                VaultName = vaultName,
                KeyType = string.IsNullOrEmpty(keyType) ? "SSH Key" : keyType,
                PublicKey = pubKey,
                Fingerprint = fingerprint
            });
        }

        return result;
    }

    /// <summary>
    /// Reads an SSH Key item from 1Password directly into memory via stdout (zero temporary files).
    /// </summary>
    public static async Task<(string PrivateKeyPem, string? PublicKey)> ReadOnePasswordSshKeyAsync(
        string opPath,
        string itemId,
        CancellationToken ct = default)
    {
        var (exitCode, stdout, stderr) = await RunOpProcessAsync(
            opPath,
            ["item", "get", itemId, "--format", "json"],
            TimeSpan.FromSeconds(30),
            ct);

        if (exitCode != 0)
        {
            string err = string.IsNullOrWhiteSpace(stderr)
                ? $"无法从 1Password 读取密钥条目（{itemId}）。"
                : stderr.Trim();
            throw new InvalidOperationException(err);
        }

        string? privateKeyPem = null;
        string? publicKey = null;

        using var doc = JsonDocument.Parse(stdout);
        if (doc.RootElement.TryGetProperty("fields", out var fieldsEl) && fieldsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var field in fieldsEl.EnumerateArray())
            {
                string fid = (TryGetString(field, "id") ?? "").ToLowerInvariant();
                string flabel = (TryGetString(field, "label") ?? "").ToLowerInvariant();

                if (privateKeyPem is null && (fid == "private_key" || flabel == "private key"))
                {
                    // Prefer OpenSSH format if 1Password CLI provides ssh_format.openssh.value
                    if (field.TryGetProperty("ssh_format", out var sshFmt) &&
                        sshFmt.ValueKind == JsonValueKind.Object &&
                        sshFmt.TryGetProperty("openssh", out var openssh) &&
                        openssh.ValueKind == JsonValueKind.Object)
                    {
                        string? opensshVal = TryGetString(openssh, "value");
                        if (!string.IsNullOrWhiteSpace(opensshVal))
                            privateKeyPem = opensshVal.Trim() + "\n";
                    }

                    if (privateKeyPem is null)
                    {
                        string? rawVal = TryGetString(field, "value");
                        if (!string.IsNullOrWhiteSpace(rawVal))
                            privateKeyPem = rawVal.Trim() + "\n";
                    }
                }
                else if (publicKey is null && (fid == "public_key" || flabel == "public key"))
                {
                    string? pubVal = TryGetString(field, "value");
                    if (!string.IsNullOrWhiteSpace(pubVal))
                        publicKey = pubVal.Trim();
                }
            }
        }

        if (string.IsNullOrWhiteSpace(privateKeyPem))
            throw new InvalidOperationException("未能从该 1Password 条目中解析出有效私钥（private_key）。");

        return (privateKeyPem, publicKey);
    }

    private static async Task<(int ExitCode, string StdOut, string StdErr)> RunOpProcessAsync(
        string opPath,
        IReadOnlyList<string> args,
        TimeSpan timeout,
        CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = opPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (string arg in args)
            psi.ArgumentList.Add(arg);

        using var proc = new Process { StartInfo = psi };
        if (!proc.Start())
            throw new InvalidOperationException($"无法启动 1Password CLI：{opPath}");

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linkedCts.CancelAfter(timeout);

        Task<string> outTask = proc.StandardOutput.ReadToEndAsync(linkedCts.Token);
        Task<string> errTask = proc.StandardError.ReadToEndAsync(linkedCts.Token);

        try
        {
            await proc.WaitForExitAsync(linkedCts.Token);
            string stdout = await outTask;
            string stderr = await errTask;
            return (proc.ExitCode, stdout, stderr);
        }
        catch (OperationCanceledException)
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
            throw new TimeoutException("1Password CLI 响应超时，请确认 1Password 桌面端已解锁并批准授权弹窗。");
        }
    }

    private static string? TryGetString(JsonElement element, string propertyName)
    {
        if (element.TryGetProperty(propertyName, out var prop) && prop.ValueKind == JsonValueKind.String)
            return prop.GetString();
        return null;
    }
}
