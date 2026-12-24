namespace Portico.Windows.Dialogs;

public sealed record ParsedSshSpec(
    string Host,
    int? Port,
    string? Username,
    string? ProxyJump);

/// <summary>
/// Parses pasted SSH commands and URIs (e.g. <c>ssh user@host -p 2222 -J bastion</c>,
/// <c>ssh://root@10.0.0.5:2200</c>, or <c>dev@host:2222</c>) for quick endpoint entry.
/// </summary>
public static class HostSshQuickParser
{
    public static bool TryParse(string? raw, out ParsedSshSpec? parsed)
    {
        parsed = null;
        if (string.IsNullOrWhiteSpace(raw))
            return false;

        bool singleColonHostPort = raw.Count(c => c == ':') == 1
            && raw.Split(':') is [var left, var right]
            && !string.IsNullOrWhiteSpace(left)
            && !string.IsNullOrWhiteSpace(right)
            && right.All(char.IsDigit);

        if (!raw.Contains(' ')
            && !raw.Contains('@')
            && !raw.StartsWith("ssh://", StringComparison.OrdinalIgnoreCase)
            && !singleColonHostPort)
        {
            return false;
        }

        string trimmed = raw.Trim().Replace("ssh://", string.Empty, StringComparison.OrdinalIgnoreCase);
        var tokens = trimmed.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

        string? parsedPort = null;
        string? parsedUser = null;
        string? parsedHost = null;
        string? parsedJump = null;

        int idx = 0;
        while (idx < tokens.Length)
        {
            string tok = tokens[idx];
            if (tok == "-p" && idx + 1 < tokens.Length)
            {
                parsedPort = tokens[idx + 1];
                idx += 2;
                continue;
            }
            if (tok.StartsWith("-p", StringComparison.Ordinal) && tok.Length > 2 && tok[2..].All(char.IsDigit))
            {
                parsedPort = tok[2..];
                idx++;
                continue;
            }
            if (tok == "-J" && idx + 1 < tokens.Length)
            {
                parsedJump = tokens[idx + 1];
                idx += 2;
                continue;
            }
            if (tok == "-i" && idx + 1 < tokens.Length)
            {
                idx += 2;
                continue;
            }
            if (!tok.StartsWith('-') && !tok.Equals("ssh", StringComparison.OrdinalIgnoreCase))
            {
                string hostPart = tok;
                int at = tok.IndexOf('@');
                if (at > 0 && at < tok.Length - 1)
                {
                    parsedUser = tok[..at];
                    hostPart = tok[(at + 1)..];
                }
                if (hostPart.Count(c => c == ':') == 1)
                {
                    var hp = hostPart.Split(':', 2);
                    if (hp.Length == 2 && !string.IsNullOrEmpty(hp[1]) && hp[1].All(char.IsDigit))
                    {
                        hostPart = hp[0];
                        parsedPort = hp[1];
                    }
                }
                parsedHost = hostPart;
            }
            idx++;
        }

        if (string.IsNullOrWhiteSpace(parsedHost))
            return false;

        int? validPort = null;
        if (!string.IsNullOrEmpty(parsedPort) && int.TryParse(parsedPort, out int p) && p is >= 1 and <= 65535)
            validPort = p;

        parsed = new ParsedSshSpec(parsedHost, validPort, parsedUser, parsedJump);
        return true;
    }
}
