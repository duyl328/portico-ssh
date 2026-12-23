use std::collections::BTreeMap;

use base64::Engine;
use base64::engine::general_purpose::STANDARD as B64;

use crate::ai::remote_dev::is_valid_env_key;
use crate::ai::win_shell_compat::{
    EncodedRemoteCommand, WIN_UTF8_PREAMBLE, encode_win_user_command_payload,
    rewrite_powershell_chaining,
};

/// Encodes an internal Portico PowerShell helper script as UTF-16LE Base64 for
/// `powershell -OutputFormat Text -EncodedCommand` with full UTF-8/CP65001 setup so Windows
/// `cmd.exe` and GBK locales never emit CLIXML or mangle quotes/Unicode.
pub fn encode_powershell(ps_body: &str) -> String {
    let full = format!(
        "$ErrorActionPreference='SilentlyContinue'; $ProgressPreference='SilentlyContinue'; {WIN_UTF8_PREAMBLE}; {ps_body}"
    );
    let utf16: Vec<u8> = full.encode_utf16().flat_map(|u| u.to_le_bytes()).collect();
    let encoded = B64.encode(utf16);
    format!("powershell -NoProfile -NonInteractive -OutputFormat Text -EncodedCommand {encoded}")
}

/// Encodes a user/agent command for Windows PowerShell without suppressing command errors,
/// rewriting POSIX `&&`/`||` chains, forcing `-OutputFormat Text` + UTF-8/CP65001 output, and
/// propagating unhandled PowerShell/.NET exceptions as a non-zero exit code.
pub fn encode_powershell_user_command(ps_body: &str) -> String {
    let rewritten = rewrite_powershell_chaining(ps_body);
    let full = format!(
        "$ProgressPreference='SilentlyContinue'; {WIN_UTF8_PREAMBLE}; $__p_ok=$true\n\
         {rewritten}\n\
         if (-not $__p_ok) {{ \
           if ($LASTEXITCODE -and $LASTEXITCODE -ne 0) {{ exit $LASTEXITCODE }} else {{ exit 1 }} \
         }} elseif (-not $?) {{ \
           if ($LASTEXITCODE -and $LASTEXITCODE -ne 0) {{ exit $LASTEXITCODE }} \
           elseif ($ErrorActionPreference -notin @('SilentlyContinue','Ignore') -and $Error.Count -gt 0 -and (-not $Error[0].InvocationInfo -or $Error[0].InvocationInfo.BoundParameters['ErrorAction'] -notin @('SilentlyContinue','Ignore'))) {{ exit 1 }} \
         }} elseif ($LASTEXITCODE -and $LASTEXITCODE -ne 0) {{ \
           exit $LASTEXITCODE \
         }}"
    );
    let utf16: Vec<u8> = full.encode_utf16().flat_map(|u| u.to_le_bytes()).collect();
    let encoded = B64.encode(utf16);
    format!("powershell -NoProfile -NonInteractive -OutputFormat Text -EncodedCommand {encoded}")
}

/// Strips Windows PowerShell `#< CLIXML` XML envelopes if a remote host still emits CLIXML on stderr
/// (e.g. parse-time errors or legacy InformationRecord/Progress streams), extracting plain text lines.
pub fn strip_powershell_clixml(input: &str) -> String {
    if !input.contains("#< CLIXML") && !input.contains("<Objs Version=\"1.1.0.1\"") {
        return input.to_string();
    }
    let mut out_lines: Vec<String> = Vec::new();
    for line in input.lines() {
        let trimmed = line.trim();
        if trimmed == "#< CLIXML" {
            continue;
        }
        if trimmed.contains("<Objs ") && trimmed.contains("schemas.microsoft.com/powershell") {
            let extracted = extract_clixml_strings(trimmed);
            if !extracted.is_empty() {
                out_lines.push(extracted);
            }
        } else {
            out_lines.push(line.to_string());
        }
    }
    out_lines.join("\n")
}

fn extract_clixml_strings(xml: &str) -> String {
    // PowerShell `Write-Host` writes an `InformationRecord` CLIXML blob to stderr whose text
    // was already emitted to stdout; its `<S N="ForegroundColor">Gray</S><S N="User">...</S>`
    // metadata fields would otherwise turn into garbled noise.
    if xml.contains("System.Management.Automation.InformationRecord")
        && !xml.contains("S=\"Error\"")
        && !xml.contains("S=\"Warning\"")
    {
        return String::new();
    }

    let mut out = String::new();
    let mut rest = xml;
    while let Some(s_start) = rest.find("<S ") {
        let after_tag_start = &rest[s_start + 3..];
        let Some(tag_end) = after_tag_start.find('>') else {
            break;
        };
        let attrs = &after_tag_start[..tag_end];
        let body_start = &after_tag_start[tag_end + 1..];
        let Some(close_idx) = body_start.find("</S>") else {
            break;
        };
        let payload = &body_start[..close_idx];
        rest = &body_start[close_idx + 4..];

        // Keep only actual stream text (`S="Error"`, `S="Warning"`, `S="Verbose"`, `S="Debug"`)
        // or message fields; skip progress records and HostInformationMessage metadata attributes.
        let is_stream_text = attrs.contains("S=\"Error\"")
            || attrs.contains("S=\"Warning\"")
            || attrs.contains("S=\"Verbose\"")
            || attrs.contains("S=\"Debug\"")
            || attrs.contains("N=\"Message\"");
        let is_noisy_meta = attrs.contains("S=\"progress\"")
            || attrs.contains("N=\"ForegroundColor\"")
            || attrs.contains("N=\"BackgroundColor\"")
            || attrs.contains("N=\"Source\"")
            || attrs.contains("N=\"User\"")
            || attrs.contains("N=\"Computer\"");
        if is_noisy_meta || (!is_stream_text && attrs.contains("N=\"")) {
            continue;
        }
        let decoded = payload
            .replace("_x000D__x000A_", "\n")
            .replace("_x000A_", "\n")
            .replace("_x000D_", "")
            .replace("&lt;", "<")
            .replace("&gt;", ">")
            .replace("&quot;", "\"")
            .replace("&apos;", "'")
            .replace("&amp;", "&");
        out.push_str(&decoded);
    }
    out.trim().to_string()
}

/// Normalizes SFTP-style `/C:/Users/alice` or forward-slash paths to native Windows paths (`C:\Users\alice`).
pub fn normalize_win_path(raw: &str) -> String {
    let trimmed = raw.trim();
    if trimmed.is_empty() || trimmed == "." {
        return ".".to_string();
    }
    if trimmed == "~" {
        return "$env:USERPROFILE".to_string();
    }
    if let Some(rest) = trimmed.strip_prefix("~/") {
        return format!("$env:USERPROFILE\\{}", rest.replace('/', "\\"));
    }
    let bytes = trimmed.as_bytes();
    // Convert `/C:/foo` -> `C:\foo`
    if bytes.len() >= 3 && bytes[0] == b'/' && bytes[1].is_ascii_alphabetic() && bytes[2] == b':' {
        return trimmed[1..].replace('/', "\\");
    }
    if bytes.len() >= 2 && bytes[0].is_ascii_alphabetic() && bytes[1] == b':' {
        return trimmed.replace('/', "\\");
    }
    trimmed.replace('/', "\\")
}

fn ps_path_expr(raw: &str) -> String {
    let norm = normalize_win_path(raw);
    if let Some(rest) = norm.strip_prefix("$env:USERPROFILE") {
        let escaped = rest.replace('\'', "''");
        if escaped.is_empty() {
            "$env:USERPROFILE".to_string()
        } else {
            format!("($env:USERPROFILE + '{escaped}')")
        }
    } else {
        format!("'{}'", norm.replace('\'', "''"))
    }
}

fn ps_single_quote(s: &str) -> String {
    format!("'{}'", s.replace('\'', "''"))
}

pub fn build_win_fs_list_command(path: &str) -> String {
    if path.trim() == "/" {
        return encode_powershell(
            "Get-PSDrive -PSProvider FileSystem | Sort-Object Name | ForEach-Object { Write-Output (\"d`t-`t$($_.Name):\\\") }",
        );
    }
    let p = ps_path_expr(path);
    encode_powershell(&format!(
        "$p={p}; if(!(Test-Path -LiteralPath $p)){{ [Console]::Error.WriteLine('path not found: '+$p); exit 1 }}; \
         Get-ChildItem -LiteralPath $p -Force | Sort-Object @{{e={{!$_.PSIsContainer}}}}, Name | ForEach-Object {{ \
           $t=if($_.PSIsContainer){{'d'}}else{{'-'}}; $sz=if($_.PSIsContainer){{'-'}}else{{$_.Length}}; \
           Write-Output (\"$t`t$sz`t$($_.Name)\") }}"
    ))
}

pub fn build_win_fs_read_with_hash_command(path: &str, start: usize, end: usize) -> String {
    let p = ps_path_expr(path);
    encode_powershell(&format!(
        "$p={p}; if(!(Test-Path -LiteralPath $p -PathType Leaf)){{ [Console]::Error.WriteLine('file not found: '+$p); exit 1 }}; \
         $h=(Get-FileHash -LiteralPath $p -Algorithm SHA256).Hash.ToLower(); \
         Write-Output ('PORTICO_HASH='+$h); \
         $lines=Get-Content -LiteralPath $p -Encoding UTF8; \
         if($null -eq $lines){{ exit 0 }}; \
         if($lines -is [string]){{ $lines=@($lines) }}; \
         $s=[Math]::Max(1,{start})-1; $e=[Math]::Min($lines.Count,{end})-1; \
         for($i=$s; $i -le $e; $i++){{ Write-Output $lines[$i] }}"
    ))
}

pub fn build_win_fs_fetch_b64_command(path: &str) -> String {
    let p = ps_path_expr(path);
    encode_powershell(&format!(
        "$p={p}; if(!(Test-Path -LiteralPath $p -PathType Leaf)){{ [Console]::Error.WriteLine('file not found: '+$p); exit 1 }}; \
         $item=Get-Item -LiteralPath $p; \
         if($item.Length -gt 1048576){{ [Console]::Error.WriteLine('file exceeds 1MiB patch limit'); exit 2 }}; \
         $h=(Get-FileHash -LiteralPath $p -Algorithm SHA256).Hash.ToLower(); \
         Write-Output ('PORTICO_HASH='+$h); \
         $b=[IO.File]::ReadAllBytes($item.FullName); \
         Write-Output ([Convert]::ToBase64String($b))"
    ))
}

/// Builds a Windows atomic write command whose file bytes are delivered via SSH stdin (pure ASCII
/// Base64), avoiding Windows `cmd.exe`'s 8191-char command-line cap for files up to 1 MiB.
pub fn build_win_atomic_write_stdin_command(
    target_path: &str,
    new_content: &[u8],
    backup_path: &str,
    overwrite: bool,
    create_parents: bool,
    expected_hash: Option<&str>,
) -> EncodedRemoteCommand {
    let p = ps_path_expr(target_path);
    let b = ps_path_expr(backup_path);
    let exp = ps_single_quote(expected_hash.unwrap_or("").trim());
    let overwrite_flag = if overwrite { "$true" } else { "$false" };
    let parents_flag = if create_parents { "$true" } else { "$false" };

    let script = format!(
        "$ErrorActionPreference='Stop'; \
         $p={p}; $bak={b}; $exp={exp}; $ow={overwrite_flag}; $mkp={parents_flag}; \
         $exists = Test-Path -LiteralPath $p -PathType Leaf; \
         if ($exists -and -not $ow) {{ [Console]::Error.WriteLine('file already exists: '+$p); exit 3 }}; \
         if ($exists) {{ \
           $oldh=(Get-FileHash -LiteralPath $p -Algorithm SHA256).Hash.ToLower(); \
           Write-Output ('PORTICO_OLD_HASH='+$oldh); \
           if ($exp -and (-not $oldh.StartsWith($exp)) -and (-not $exp.StartsWith($oldh))) {{ \
             [Console]::Error.WriteLine('optimistic lock conflict: expected '+$exp+' got '+$oldh); exit 4 \
           }}; \
           $bdir=Split-Path -Parent $bak; if($bdir -and !(Test-Path -LiteralPath $bdir)){{ New-Item -ItemType Directory -Force -Path $bdir | Out-Null }}; \
           Copy-Item -LiteralPath $p -Destination $bak -Force; \
         }} else {{ \
           if ($exp) {{ [Console]::Error.WriteLine('optimistic lock conflict: file does not exist'); exit 4 }}; \
           $pdir=Split-Path -Parent $p; \
           if ($pdir -and !(Test-Path -LiteralPath $pdir)) {{ \
             if ($mkp) {{ New-Item -ItemType Directory -Force -Path $pdir | Out-Null }} \
             else {{ [Console]::Error.WriteLine('parent directory not found: '+$pdir); exit 5 }} \
           }} \
         }}; \
         $b64=[Console]::In.ReadToEnd().Trim(); \
         $bytes=if($b64){{ [Convert]::FromBase64String($b64) }}else{{ [byte[]]@() }}; \
         $tmp=$p+'.portico.tmp.'+$PID; \
         [IO.File]::WriteAllBytes($tmp,$bytes); \
         Move-Item -LiteralPath $tmp -Destination $p -Force; \
         $h=(Get-FileHash -LiteralPath $p -Algorithm SHA256).Hash.ToLower(); \
         Write-Output ('PORTICO_HASH='+$h)"
    );
    let mut stdin = B64.encode(new_content).into_bytes();
    stdin.push(b'\n');
    EncodedRemoteCommand {
        command: encode_powershell(&script),
        stdin: Some(stdin),
    }
}

pub fn build_win_atomic_write_b64_command(
    target_path: &str,
    new_content: &[u8],
    backup_path: &str,
) -> String {
    let encoded = B64.encode(new_content);
    let p = ps_path_expr(target_path);
    let b = ps_path_expr(backup_path);
    let b64 = ps_single_quote(&encoded);
    encode_powershell(&format!(
        "$ErrorActionPreference='Stop'; \
         $p={p}; $bak={b}; \
         $bdir=Split-Path -Parent $bak; if($bdir -and !(Test-Path -LiteralPath $bdir)){{ New-Item -ItemType Directory -Force -Path $bdir | Out-Null }}; \
         if(Test-Path -LiteralPath $p -PathType Leaf){{ Copy-Item -LiteralPath $p -Destination $bak -Force }}; \
         $bytes=[Convert]::FromBase64String({b64}); \
         $tmp=$p+'.portico.tmp.'+$PID; \
         [IO.File]::WriteAllBytes($tmp,$bytes); \
         Move-Item -LiteralPath $tmp -Destination $p -Force; \
         $h=(Get-FileHash -LiteralPath $p -Algorithm SHA256).Hash.ToLower(); \
         Write-Output ('PORTICO_HASH='+$h)"
    ))
}

pub fn build_win_fs_undo_command(target_path: &str, backup_path: &str) -> String {
    let p = ps_path_expr(target_path);
    let b = ps_path_expr(backup_path);
    encode_powershell(&format!(
        "$ErrorActionPreference='Stop'; \
         $p={p}; $bak={b}; \
         if(!(Test-Path -LiteralPath $bak -PathType Leaf)){{ [Console]::Error.WriteLine('backup not found: '+$bak); exit 1 }}; \
         Copy-Item -LiteralPath $bak -Destination $p -Force; \
         $h=(Get-FileHash -LiteralPath $p -Algorithm SHA256).Hash.ToLower(); \
         Write-Output ('PORTICO_HASH='+$h)"
    ))
}

pub fn build_win_fs_search_command(
    root: &str,
    pattern: &str,
    glob: Option<&str>,
    max_results: usize,
) -> String {
    let p = ps_path_expr(root);
    let pat = ps_single_quote(pattern);
    let cap = max_results.saturating_add(1);
    let glob_filter = glob
        .map(str::trim)
        .filter(|s| !s.is_empty())
        .map(|g| format!("-Include {}", ps_single_quote(g)))
        .unwrap_or_default();
    let rg_glob = glob
        .map(str::trim)
        .filter(|s| !s.is_empty())
        .map(|g| format!("-g {}", ps_single_quote(g)))
        .unwrap_or_default();

    encode_powershell(&format!(
        "$root={p}; $pat={pat}; \
         if(Get-Command rg -ErrorAction SilentlyContinue){{ \
           Write-Output 'PORTICO_TOOL=rg'; \
           rg -n --no-heading --color never --fixed-strings --max-columns 200 {rg_glob} -- $pat $root 2>$null | Select-Object -First {cap} \
         }} else {{ \
           Write-Output 'PORTICO_TOOL=select-string'; \
           Get-ChildItem -LiteralPath $root -Recurse -File {glob_filter} -ErrorAction SilentlyContinue | \
             Where-Object {{ $_.FullName -notmatch '\\\\(\\.git|node_modules|target|build|__pycache__)\\\\' }} | \
             Select-String -SimpleMatch -Pattern $pat -ErrorAction SilentlyContinue | \
             Select-Object -First {cap} | ForEach-Object {{ Write-Output (\"$($_.Path):$($_.LineNumber):$($_.Line)\") }} \
         }}"
    ))
}

pub fn build_win_repo_status_command(root: &str) -> String {
    let p = ps_path_expr(root);
    encode_powershell(&format!(
        "$r={p}; if(!(Test-Path -LiteralPath $r)){{ [Console]::Error.WriteLine('directory not found: '+$r); exit 1 }}; \
         Set-Location -LiteralPath $r; \
         Write-Output '---BRANCH---'; \
         if(Get-Command git -ErrorAction SilentlyContinue){{ git rev-parse --abbrev-ref HEAD 2>$null }}; \
         Write-Output '---STATUS---'; \
         if(Get-Command git -ErrorAction SilentlyContinue){{ git status --short 2>$null | Select-Object -First 40 }}; \
         Write-Output '---DIFF---'; \
         if(Get-Command git -ErrorAction SilentlyContinue){{ git diff --stat 2>$null | Select-Object -Last 20 }}; \
         Write-Output '---TREE---'; \
         Get-ChildItem -Force -ErrorAction SilentlyContinue | Where-Object {{ $_.Name -notin @('.git','node_modules','target','__pycache__') }} | Select-Object -First 60 | ForEach-Object {{ \
           if($_.PSIsContainer){{ Write-Output ('./'+$_.Name+'/') }} else {{ Write-Output ('./'+$_.Name) }} \
         }}"
    ))
}

pub fn build_win_service_command(service: &str) -> String {
    let svc = ps_single_quote(service);
    encode_powershell(&format!(
        "$svc={svc}; \
         $dline=$null; \
         if(Get-Command docker -ErrorAction SilentlyContinue){{ \
           $dline=(docker ps -a --format '{{{{.Names}}}}\\t{{{{.State}}}}\\t{{{{.Status}}}}' 2>$null | Where-Object {{ $_ -like ('*'+$svc+'*') }} | Select-Object -First 1) \
         }}; \
         if($dline){{ \
           $parts=$dline -split \"`t\"; \
           Write-Output 'KIND=docker'; Write-Output ('STATE='+$parts[1]); Write-Output ('DETAIL='+$parts[2]); Write-Output '---LOGS---'; \
           docker logs --tail 60 $parts[0] 2>&1 \
         }} else {{ \
           $ws=Get-Service -Name ('*'+$svc+'*') -ErrorAction SilentlyContinue | Select-Object -First 1; \
           if($ws){{ \
             Write-Output 'KIND=windows_service'; Write-Output ('STATE='+$ws.Status.ToString().ToLower()); Write-Output ('DETAIL='+$ws.DisplayName); Write-Output '---LOGS---'; \
             Get-EventLog -LogName Application -Newest 20 -ErrorAction SilentlyContinue | Where-Object {{ $_.Source -like ('*'+$svc+'*') }} | ForEach-Object {{ Write-Output ($_.TimeGenerated.ToString('s')+' '+$_.EntryType+' '+$_.Message) }} \
           }} else {{ \
             $procs=Get-Process -ErrorAction SilentlyContinue | Where-Object {{ $_.ProcessName -like ('*'+$svc+'*') }} | Select-Object -First 10; \
             if($procs){{ \
               Write-Output 'KIND=process'; Write-Output 'STATE=running'; Write-Output 'DETAIL=matched Windows process'; Write-Output '---LOGS---'; \
               $procs | ForEach-Object {{ Write-Output (\"PID=$($_.Id) $($_.ProcessName) WS=$([int]($_.WorkingSet64/1MB))MB\") }} \
             }} else {{ \
               Write-Output 'KIND=unknown'; Write-Output 'STATE=not_found'; Write-Output 'DETAIL=no matching docker/windows_service/process found'; Write-Output '---LOGS---' \
             }} \
           }} \
         }}"
    ))
}

pub fn wrap_win_command_with_context(
    command: &str,
    cwd: Option<&str>,
    env_bootstrap: Option<&str>,
) -> String {
    wrap_win_command_with_env(command, cwd, env_bootstrap, &BTreeMap::new())
}

/// Same as [`wrap_win_command_with_env`], returning an [`EncodedRemoteCommand`] that transparently
/// switches to a pure-ASCII stdin Base64 `.ps1` loader when the encoded command exceeds 4000 chars.
pub fn wrap_win_command_payload(
    command: &str,
    cwd: Option<&str>,
    env_bootstrap: Option<&str>,
    env: &BTreeMap<String, String>,
) -> EncodedRemoteCommand {
    let has_cwd = cwd.map(str::trim).filter(|s| !s.is_empty()).is_some();
    let has_boot = env_bootstrap.map(str::trim).filter(|s| !s.is_empty()).is_some();
    let has_env = env.keys().any(|k| is_valid_env_key(k));
    let trimmed_cmd = command.trim_start();
    if !has_cwd
        && !has_boot
        && !has_env
        && (trimmed_cmd.starts_with("powershell -NoProfile -NonInteractive -EncodedCommand ")
            || trimmed_cmd
                .starts_with("powershell -NoProfile -NonInteractive -OutputFormat Text -EncodedCommand "))
    {
        return EncodedRemoteCommand::inline(command.to_string());
    }
    let mut parts = Vec::new();
    for (k, v) in env {
        if is_valid_env_key(k) {
            let escaped = v.replace('\'', "''");
            parts.push(format!("$env:{k} = '{escaped}'"));
        }
    }
    if let Some(dir) = cwd.map(str::trim).filter(|s| !s.is_empty()) {
        parts.push(format!("Set-Location -LiteralPath {}", ps_path_expr(dir)));
    }
    if let Some(boot) = env_bootstrap.map(str::trim).filter(|s| !s.is_empty()) {
        parts.push(boot.to_string());
    }
    parts.push(command.to_string());
    encode_win_user_command_payload(&parts.join("\n"))
}

pub fn wrap_win_command_with_env(
    command: &str,
    cwd: Option<&str>,
    env_bootstrap: Option<&str>,
    env: &BTreeMap<String, String>,
) -> String {
    let has_cwd = cwd.map(str::trim).filter(|s| !s.is_empty()).is_some();
    let has_boot = env_bootstrap.map(str::trim).filter(|s| !s.is_empty()).is_some();
    let has_env = env.keys().any(|k| is_valid_env_key(k));
    let trimmed_cmd = command.trim_start();
    if !has_cwd
        && !has_boot
        && !has_env
        && (trimmed_cmd.starts_with("powershell -NoProfile -NonInteractive -EncodedCommand ")
            || trimmed_cmd
                .starts_with("powershell -NoProfile -NonInteractive -OutputFormat Text -EncodedCommand "))
    {
        return command.to_string();
    }
    let mut parts = Vec::new();
    for (k, v) in env {
        if is_valid_env_key(k) {
            let escaped = v.replace('\'', "''");
            parts.push(format!("$env:{k} = '{escaped}'"));
        }
    }
    if let Some(dir) = cwd.map(str::trim).filter(|s| !s.is_empty()) {
        parts.push(format!("Set-Location -LiteralPath {}", ps_path_expr(dir)));
    }
    if let Some(boot) = env_bootstrap.map(str::trim).filter(|s| !s.is_empty()) {
        parts.push(boot.to_string());
    }
    parts.push(command.to_string());
    encode_powershell_user_command(&parts.join("; "))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn normalizes_sftp_and_windows_drive_paths() {
        assert_eq!(normalize_win_path("/C:/Users/alice/app"), r"C:\Users\alice\app");
        assert_eq!(normalize_win_path("D:/work/repo"), r"D:\work\repo");
        assert_eq!(normalize_win_path("~/Documents"), r"$env:USERPROFILE\Documents");
        assert_eq!(normalize_win_path("."), ".");
    }

    #[test]
    fn encodes_powershell_commands_as_pure_ascii_base64() {
        let cmd = build_win_fs_read_with_hash_command("/C:/Users/alice/测试.txt", 1, 50);
        assert!(cmd.starts_with("powershell -NoProfile -NonInteractive -OutputFormat Text -EncodedCommand "));
        assert!(cmd.is_ascii());
    }

    #[test]
    fn strips_write_host_information_record_clixml_metadata_noise() {
        let raw = "#< CLIXML\n<Objs Version=\"1.1.0.1\" xmlns=\"http://schemas.microsoft.com/powershell/2004/04\"><Obj S=\"information\" RefId=\"0\"><TN RefId=\"0\"><T>System.Management.Automation.InformationRecord</T></TN><Props><Obj N=\"MessageData\" RefId=\"1\"><Props><S N=\"Message\">qa_exit=1</S><S N=\"ForegroundColor\">Gray</S><S N=\"BackgroundColor\">Black</S></Props></Obj><S N=\"Source\">Write-Host</S><S N=\"User\">DESKTOP-I6U1EDQ\\weiyp</S><S N=\"Computer\">DESKTOP-I6U1EDQ</S></Props></Obj></Objs>";
        let cleaned = strip_powershell_clixml(raw);
        assert!(cleaned.is_empty(), "expected Write-Host InformationRecord CLIXML noise to be dropped, got: {cleaned:?}");
    }

    #[test]
    fn user_command_wrapper_does_not_suppress_errors() {
        let wrapped = wrap_win_command_with_context("Get-Item C:\\missing # comment", None, None);
        let b64 = wrapped
            .strip_prefix("powershell -NoProfile -NonInteractive -OutputFormat Text -EncodedCommand ")
            .expect("expected OutputFormat Text EncodedCommand prefix");
        let bytes = B64.decode(b64).unwrap();
        let u16s: Vec<u16> = bytes
            .chunks_exact(2)
            .map(|c| u16::from_le_bytes([c[0], c[1]]))
            .collect();
        let decoded = String::from_utf16(&u16s).unwrap();
        assert!(!decoded.contains("ErrorActionPreference='SilentlyContinue'"));
        assert!(decoded.contains("Get-Item C:\\missing # comment\nif (-not $__p_ok)"));
        assert!(decoded.contains("BoundParameters['ErrorAction']"));
        assert!(decoded.contains("exit 1"));
    }

    #[test]
    fn strips_powershell_clixml_to_plain_text() {
        let raw = "#< CLIXML\n<Objs Version=\"1.1.0.1\" xmlns=\"http://schemas.microsoft.com/powershell/2004/04\"><S S=\"Error\">boom &amp; fail_x000D__x000A_</S><S S=\"progress\">ignore me</S></Objs>";
        let cleaned = strip_powershell_clixml(raw);
        assert_eq!(cleaned, "boom & fail");
        assert!(!cleaned.contains("CLIXML"));
    }
}
