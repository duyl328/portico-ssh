use base64::Engine;
use base64::engine::general_purpose::STANDARD as B64;

/// Maximum safe command-line length for Windows OpenSSH (`cmd.exe` caps at ~8191 chars).
/// Above this threshold, Portico transparently switches to an ASCII Base64 stdin loader
/// executing a temporary UTF-8 BOM `.ps1` file (zero length limit, zero GBK/CP936 corruption).
pub const WIN_MAX_INLINE_CMD_LEN: usize = 4000;

/// Full UTF-8 console setup for Windows PowerShell 5.1 / 7 so both PowerShell cmdlets and
/// native Win32/CRT/.NET EXEs (`dotnet`, `git`, `cargo`, `cmd`, `tasklist`) emit UTF-8 on
/// Chinese/CJK (CP936/GBK) Windows hosts without polluting `$LASTEXITCODE`.
pub const WIN_UTF8_PREAMBLE: &str = "try { $null = & chcp.com 65001 2>$null } catch {}; \
$__p_u8 = [System.Text.UTF8Encoding]::new($false); \
[Console]::InputEncoding = $__p_u8; \
[Console]::OutputEncoding = $__p_u8; \
$OutputEncoding = $__p_u8; \
$LASTEXITCODE = 0";

/// Remote command ready to dispatch over SSH, with optional stdin payload for long scripts
/// or atomic file writes that would otherwise exceed `cmd.exe` / `ARG_MAX` limits.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct EncodedRemoteCommand {
    pub command: String,
    pub stdin: Option<Vec<u8>>,
}

impl EncodedRemoteCommand {
    pub fn inline(command: String) -> Self {
        Self {
            command,
            stdin: None,
        }
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum ChainOp {
    And,
    Or,
}

/// Rewrites POSIX-style top-level `&&` and `||` operators into PowerShell 5.1-compatible
/// short-circuit statements while leaving quotes (`'...'`, `"..."`), here-strings
/// (`@'...'@`, `@"..."@`), comments (`#...`), and nested `(...)`/`{...}`/`[...]` untouched.
///
/// If no top-level `&&` or `||` is present, returns the input unchanged.
pub fn rewrite_powershell_chaining(script: &str) -> String {
    if !script.contains("&&") && !script.contains("||") {
        return script.to_string();
    }

    let statements = split_top_level_statements(script);
    let mut any_rewritten = false;
    let mut out_stmts = Vec::with_capacity(statements.len());

    for stmt in statements {
        if let Some(rewritten) = rewrite_statement_chain(stmt) {
            any_rewritten = true;
            out_stmts.push(rewritten);
        } else {
            out_stmts.push(stmt.to_string());
        }
    }

    if !any_rewritten {
        return script.to_string();
    }
    out_stmts.join("\n")
}

/// Splits a PowerShell script on top-level newlines (outside quotes, here-strings, and brackets)
/// so each logical line can be inspected for `&&` / `||` independently.
fn split_top_level_statements(script: &str) -> Vec<&str> {
    let bytes = script.as_bytes();
    let len = bytes.len();
    let mut out = Vec::new();
    let mut start = 0usize;
    let mut i = 0usize;
    let mut in_single = false;
    let mut in_double = false;
    let mut here_single = false;
    let mut here_double = false;
    let mut in_comment = false;
    let mut paren_depth: usize = 0;
    let mut brace_depth: usize = 0;
    let mut bracket_depth: usize = 0;

    while i < len {
        let b = bytes[i];
        if here_single {
            if b == b'\n' && i + 2 < len && bytes[i + 1] == b'\'' && bytes[i + 2] == b'@' {
                here_single = false;
                i += 3;
                continue;
            }
            i += 1;
            continue;
        }
        if here_double {
            if b == b'\n' && i + 2 < len && bytes[i + 1] == b'"' && bytes[i + 2] == b'@' {
                here_double = false;
                i += 3;
                continue;
            }
            i += 1;
            continue;
        }
        if in_comment {
            if b == b'\n' {
                in_comment = false;
                if paren_depth == 0 && brace_depth == 0 && bracket_depth == 0 {
                    out.push(&script[start..i]);
                    start = i + 1;
                }
            }
            i += 1;
            continue;
        }
        if in_single {
            if b == b'\'' {
                if i + 1 < len && bytes[i + 1] == b'\'' {
                    i += 2;
                    continue;
                }
                in_single = false;
            }
            i += 1;
            continue;
        }
        if in_double {
            if b == b'`' && i + 1 < len {
                i += 2;
                continue;
            }
            if b == b'"' {
                in_double = false;
            }
            i += 1;
            continue;
        }

        // Here-string openings `@'` or `@"` followed by newline
        if b == b'@' && i + 2 < len {
            let next = bytes[i + 1];
            if (next == b'\'' || next == b'"')
                && (bytes[i + 2] == b'\n'
                    || (bytes[i + 2] == b'\r' && i + 3 < len && bytes[i + 3] == b'\n'))
            {
                if next == b'\'' {
                    here_single = true;
                } else {
                    here_double = true;
                }
                i += 2;
                continue;
            }
        }

        match b {
            b'\'' => in_single = true,
            b'"' => in_double = true,
            b'#' => in_comment = true,
            b'(' => paren_depth += 1,
            b')' => paren_depth = paren_depth.saturating_sub(1),
            b'{' => brace_depth += 1,
            b'}' => brace_depth = brace_depth.saturating_sub(1),
            b'[' => bracket_depth += 1,
            b']' => bracket_depth = bracket_depth.saturating_sub(1),
            b'\n' if paren_depth == 0 && brace_depth == 0 && bracket_depth == 0 => {
                out.push(&script[start..i]);
                start = i + 1;
            }
            _ => {}
        }
        i += 1;
    }
    if start <= len {
        out.push(&script[start..]);
    }
    out
}

fn rewrite_statement_chain(stmt: &str) -> Option<String> {
    let bytes = stmt.as_bytes();
    let len = bytes.len();
    let mut parts: Vec<(Option<ChainOp>, &str)> = Vec::new();
    let mut seg_start = 0usize;
    let mut pending_op: Option<ChainOp> = None;
    let mut i = 0usize;

    let mut in_single = false;
    let mut in_double = false;
    let mut paren_depth: usize = 0;
    let mut brace_depth: usize = 0;
    let mut bracket_depth: usize = 0;

    let mut comment_pos: Option<usize> = None;
    while i < len {
        let b = bytes[i];
        if in_single {
            if b == b'\'' {
                if i + 1 < len && bytes[i + 1] == b'\'' {
                    i += 2;
                    continue;
                }
                in_single = false;
            }
            i += 1;
            continue;
        }
        if in_double {
            if b == b'`' && i + 1 < len {
                i += 2;
                continue;
            }
            if b == b'"' {
                in_double = false;
            }
            i += 1;
            continue;
        }
        if b == b'#' && paren_depth == 0 && brace_depth == 0 && bracket_depth == 0 {
            comment_pos = Some(i);
            break;
        }
        match b {
            b'\'' => in_single = true,
            b'"' => in_double = true,
            b'(' => paren_depth += 1,
            b')' => paren_depth = paren_depth.saturating_sub(1),
            b'{' => brace_depth += 1,
            b'}' => brace_depth = brace_depth.saturating_sub(1),
            b'[' => bracket_depth += 1,
            b']' => bracket_depth = bracket_depth.saturating_sub(1),
            b'&' if paren_depth == 0
                && brace_depth == 0
                && bracket_depth == 0
                && i + 1 < len
                && bytes[i + 1] == b'&' =>
            {
                let seg = stmt[seg_start..i].trim();
                if !seg.is_empty() {
                    parts.push((pending_op, seg));
                }
                pending_op = Some(ChainOp::And);
                seg_start = i + 2;
                i += 2;
                continue;
            }
            b'|' if paren_depth == 0
                && brace_depth == 0
                && bracket_depth == 0
                && i + 1 < len
                && bytes[i + 1] == b'|' =>
            {
                let seg = stmt[seg_start..i].trim();
                if !seg.is_empty() {
                    parts.push((pending_op, seg));
                }
                pending_op = Some(ChainOp::Or);
                seg_start = i + 2;
                i += 2;
                continue;
            }
            _ => {}
        }
        i += 1;
    }

    if parts.is_empty() {
        return None;
    }

    let tail_end = comment_pos.unwrap_or(len);
    let tail = stmt[seg_start..tail_end].trim();
    if !tail.is_empty() {
        parts.push((pending_op, tail));
    }

    let mut rendered = String::from("$__p_ok = $true");
    for (op, seg) in parts {
        let step = format!(
            "$LASTEXITCODE = 0; {seg}\n$__p_ok = ($? -and (-not $LASTEXITCODE -or $LASTEXITCODE -eq 0))"
        );
        match op {
            None => {
                rendered.push_str("\n");
                rendered.push_str(&step);
            }
            Some(ChainOp::And) => {
                rendered.push_str("\nif ($__p_ok) {\n");
                rendered.push_str(&step);
                rendered.push_str("\n}");
            }
            Some(ChainOp::Or) => {
                rendered.push_str("\nif (-not $__p_ok) {\n");
                rendered.push_str(&step);
                rendered.push_str("\n}");
            }
        }
    }
    Some(rendered)
}

/// Encodes a user PowerShell script either as an inline `-EncodedCommand` (when <= 4000 chars)
/// or as a pure-ASCII stdin Base64 loader executing a temporary UTF-8 BOM `.ps1` file (when
/// longer, completely eliminating Windows `cmd.exe`'s 8191-char limit and CP936/GBK corruption).
pub fn encode_win_user_command_payload(ps_body: &str) -> EncodedRemoteCommand {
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
    let inline = format!(
        "powershell -NoProfile -NonInteractive -OutputFormat Text -EncodedCommand {}",
        B64.encode(&utf16)
    );
    if inline.len() <= WIN_MAX_INLINE_CMD_LEN {
        return EncodedRemoteCommand::inline(inline);
    }

    // Stdin loader: pure ASCII command (~320 chars) + pure ASCII Base64 of UTF-8 BOM script on stdin.
    let mut utf8_bom = Vec::with_capacity(full.len() + 3);
    utf8_bom.extend_from_slice(&[0xEF, 0xBB, 0xBF]);
    utf8_bom.extend_from_slice(full.as_bytes());
    let mut b64_stdin = B64.encode(&utf8_bom).into_bytes();
    b64_stdin.push(b'\n');

    let loader = "$b=[Console]::In.ReadToEnd().Trim(); \
        $f=Join-Path ([IO.Path]::GetTempPath()) ('portico-'+[Guid]::NewGuid().ToString('N')+'.ps1'); \
        try { [IO.File]::WriteAllBytes($f,[Convert]::FromBase64String($b)); & $f; if ($LASTEXITCODE) { exit $LASTEXITCODE } } \
        finally { Remove-Item -LiteralPath $f -Force -ErrorAction SilentlyContinue }";
    let loader_utf16: Vec<u8> = loader.encode_utf16().flat_map(|u| u.to_le_bytes()).collect();
    let loader_cmd = format!(
        "powershell -NoProfile -NonInteractive -OutputFormat Text -EncodedCommand {}",
        B64.encode(&loader_utf16)
    );

    EncodedRemoteCommand {
        command: loader_cmd,
        stdin: Some(b64_stdin),
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn rewrites_and_or_chaining_while_preserving_quotes_and_braces() {
        let plain = "Get-Process | Select-Object -First 5";
        assert_eq!(rewrite_powershell_chaining(plain), plain);

        let quoted = "Write-Output 'a && b' \"c || d\"";
        assert_eq!(rewrite_powershell_chaining(quoted), quoted);

        let chained = "dotnet build && dotnet test || echo failed";
        let out = rewrite_powershell_chaining(chained);
        assert!(out.contains("dotnet build\n$__p_ok ="));
        assert!(out.contains("if ($__p_ok) {\n$LASTEXITCODE = 0; dotnet test\n"));
        assert!(out.contains("if (-not $__p_ok) {\n$LASTEXITCODE = 0; echo failed\n"));

        let with_braces = "if ($true) { Write-Output 'x && y' } && echo ok";
        let out2 = rewrite_powershell_chaining(with_braces);
        assert!(out2.contains("if ($true) { Write-Output 'x && y' }"));
        assert!(out2.contains("if ($__p_ok) {\n$LASTEXITCODE = 0; echo ok\n"));
    }

    #[test]
    fn handles_trailing_comments_here_strings_escaped_quotes_and_single_ops() {
        // Regression test: trailing `# comment` must NOT comment out the closing brace `}`!
        let with_comment = "dotnet build && dotnet test # run tests";
        let out = rewrite_powershell_chaining(with_comment);
        assert!(!out.contains("# run tests"), "trailing comment must be stripped safely: {out}");
        assert!(out.contains("dotnet test\n$__p_ok ="));
        assert!(out.trim_end().ends_with('}'));

        // Here-strings containing `&&` / `||` must be preserved verbatim.
        let here = "$x = @'\nline1 && line2\nline3 || line4\n'@\nWrite-Output $x";
        assert_eq!(rewrite_powershell_chaining(here), here);

        // Escaped quotes inside single & double strings must not confuse the lexer.
        let escaped = "Write-Output 'it''s && fine' \"say `\"a || b`\"\" && echo ok";
        let out_esc = rewrite_powershell_chaining(escaped);
        assert!(out_esc.contains("Write-Output 'it''s && fine' \"say `\"a || b`\"\""));
        assert!(out_esc.contains("if ($__p_ok) {\n$LASTEXITCODE = 0; echo ok\n"));

        // Single `&` call operator and single `|` pipeline must remain intact alongside `&&`.
        let single_ops = "& 'C:\\Program Files\\dotnet\\dotnet.exe' --version && Get-Process | Select-Object -First 3";
        let out_ops = rewrite_powershell_chaining(single_ops);
        assert!(out_ops.contains("& 'C:\\Program Files\\dotnet\\dotnet.exe' --version"));
        assert!(out_ops.contains("Get-Process | Select-Object -First 3"));

        // Multi-line script: only chained lines are rewritten; plain lines remain untouched.
        let multi = "Write-Output 'start'\ndotnet build && dotnet test\nWrite-Output 'end'";
        let out_multi = rewrite_powershell_chaining(multi);
        assert!(out_multi.starts_with("Write-Output 'start'\n$__p_ok = $true"));
        assert!(out_multi.ends_with("\nWrite-Output 'end'"));
    }

    #[test]
    fn stress_128kb_utf8_script_switches_to_short_stdin_loader_with_bom() {
        let huge = format!(
            "Write-Output '{}'\nWrite-Output 'tail' && Write-Output 'done'",
            "中文压测ABC123!@#$%^&*()".repeat(4000)
        );
        assert!(huge.len() > 100_000);
        let payload = encode_win_user_command_payload(&huge);
        assert!(payload.command.len() < 1000);
        let stdin = payload.stdin.expect("128KB script must use stdin");
        let decoded = B64.decode(stdin.trim_ascii()).unwrap();
        assert_eq!(&decoded[0..3], &[0xEF, 0xBB, 0xBF]);
        let script = std::str::from_utf8(&decoded[3..]).unwrap();
        assert!(script.contains("中文压测ABC123"));
        assert!(script.contains("if ($__p_ok) {\n$LASTEXITCODE = 0; Write-Output 'done'\n"));
    }

    #[test]
    fn switches_to_stdin_loader_when_script_exceeds_inline_limit() {
        let short = encode_win_user_command_payload("echo hi");
        assert!(short.stdin.is_none());
        assert!(short.command.len() <= WIN_MAX_INLINE_CMD_LEN);

        let huge = format!("Write-Output '{}'", "中文测试1234567890".repeat(300));
        let long = encode_win_user_command_payload(&huge);
        assert!(long.stdin.is_some());
        assert!(long.command.len() < 1000, "loader command must stay short: {}", long.command.len());
        let decoded = B64.decode(long.stdin.unwrap().trim_ascii()).unwrap();
        assert_eq!(&decoded[0..3], &[0xEF, 0xBB, 0xBF]);
        let script = std::str::from_utf8(&decoded[3..]).unwrap();
        assert!(script.contains("chcp.com 65001"));
        assert!(script.contains("中文测试1234567890"));
    }
}
