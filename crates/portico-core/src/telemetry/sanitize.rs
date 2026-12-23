/// Centralized secret scrubbing for all persisted telemetry, trace, panic, and diagnostic logs.
///
/// Security boundary: NEVER allow plaintext passwords, SSH private keys, Vault passphrases,
/// sudo passwords, Bearer/API tokens, or 2FA/OTP codes to reach disk or diagnostic exports.

pub const MAX_DETAIL_BYTES: usize = 4096;

const SENSITIVE_KEYS: &[&str] = &[
    "password",
    "passwd",
    "passphrase",
    "secret",
    "token",
    "api_key",
    "apikey",
    "authorization",
    "cookie",
    "otp",
    "totp",
    "pin",
    "private_key",
    "sudo_password",
    "vault_password",
    "credential",
    "pass",
    "key",
];

fn is_sensitive_key(raw_key: &str) -> bool {
    let cleaned = raw_key
        .trim_matches(|c: char| !c.is_ascii_alphanumeric() && c != '_' && c != '-')
        .to_ascii_lowercase();
    if cleaned.is_empty() {
        return false;
    }
    // Avoid false-positives on benign keys like "pubkey_type", "keyboard", "monkey", "primary_key_count".
    if matches!(
        cleaned.as_str(),
        "keyboard" | "hotkey" | "shortcut_key" | "key_type" | "key_id" | "key_name" | "key_count"
    ) {
        return false;
    }
    SENSITIVE_KEYS.iter().any(|k| {
        if *k == "key" || *k == "pass" {
            cleaned == *k || cleaned.ends_with(&format!("_{k}")) || cleaned.starts_with(&format!("{k}_"))
        } else {
            cleaned.contains(k)
        }
    })
}

fn sanitize_single_line_tokens(line: &str, max_bytes: Option<usize>) -> String {
    let trimmed = line.trim();
    if trimmed.contains("PRIVATE KEY") {
        return "[redacted private key material]".into();
    }

    let mut out = String::with_capacity(trimmed.len().min(max_bytes.unwrap_or(trimmed.len())));
    let mut redact_next_token = false;

    for tok in trimmed.split_whitespace() {
        if !out.is_empty() {
            out.push(' ');
        }

        if redact_next_token {
            let lower_next = tok.to_ascii_lowercase();
            if lower_next == "bearer" || lower_next == "basic" {
                out.push_str(tok);
                // Keep `redact_next_token = true` so the credential following Bearer/Basic is also scrubbed!
                continue;
            }
            let suffix = preserve_trailing_delim(tok);
            if tok.starts_with('"') {
                let inner_suffix = suffix.strip_prefix('"').unwrap_or(suffix);
                out.push_str(&format!("\"[REDACTED]\"{inner_suffix}"));
            } else {
                out.push_str(&format!("[REDACTED]{suffix}"));
            }
            redact_next_token = false;
            continue;
        }

        let lower = tok.to_ascii_lowercase();

        // Authorization / SSH key material prefixes
        if lower == "bearer" || lower == "basic" {
            out.push_str(tok);
            redact_next_token = true;
            continue;
        }
        if lower.starts_with("bearer:")
            || lower.starts_with("basic:")
            || lower.starts_with("ssh-ed25519")
            || lower.starts_with("ssh-rsa")
            || lower.starts_with("ecdsa-sha2-")
            || lower.starts_with("sk-ssh-")
        {
            out.push_str("[REDACTED]");
            continue;
        }

        // key=value pairs (e.g. password=secret, token=abc123)
        if let Some((k, v)) = tok.split_once('=') {
            if is_sensitive_key(k) {
                let suffix = preserve_trailing_delim(v);
                out.push_str(&format!("{k}=[REDACTED]{suffix}"));
                continue;
            }
        }

        // JSON / colon pairs (e.g. "password":"secret" or password:secret)
        if let Some((k, v)) = tok.split_once(':') {
            if is_sensitive_key(k) {
                if v.is_empty() {
                    // Separated value like `"password": "secret"`
                    out.push_str(tok);
                    redact_next_token = true;
                } else {
                    let suffix = preserve_trailing_delim(v);
                    if v.starts_with('"') {
                        let inner_suffix = suffix.strip_prefix('"').unwrap_or(suffix);
                        out.push_str(&format!("{k}:\"[REDACTED]\"{inner_suffix}"));
                    } else {
                        out.push_str(&format!("{k}:[REDACTED]{suffix}"));
                    }
                }
                continue;
            }
        }

        out.push_str(tok);

        if let Some(limit) = max_bytes {
            if out.len() >= limit {
                truncate_utf8_with_ellipsis(&mut out, limit);
                break;
            }
        }
    }

    if let Some(limit) = max_bytes {
        if out.len() > limit {
            truncate_utf8_with_ellipsis(&mut out, limit);
        }
    }
    out
}

fn preserve_trailing_delim(v: &str) -> &str {
    for suffix in ["\"},", "\"}", "\",", "\"", "},", "}", ",", ")"] {
        if v.ends_with(suffix) {
            return suffix;
        }
    }
    ""
}

fn truncate_utf8_with_ellipsis(s: &mut String, max_bytes: usize) {
    if s.len() <= max_bytes {
        return;
    }
    let mut end = max_bytes.min(s.len());
    while end > 0 && !s.is_char_boundary(end) {
        end -= 1;
    }
    s.truncate(end);
    s.push('…');
}

/// Strips potential secrets (private key blocks, passwords, tokens, OTPs) before persisting
/// structured telemetry details. Preserves up to 4096 bytes for full dev error context.
pub fn sanitize_detail(input: &str) -> String {
    sanitize_single_line_tokens(input, Some(MAX_DETAIL_BYTES))
}

/// Scrubs multi-line raw logs (tracing files, panic backtraces, crash logs, JSONL files)
/// while preserving line breaks and stack trace structure.
pub fn sanitize_multiline_log(raw: &str) -> String {
    let mut out = String::with_capacity(raw.len());
    let mut in_private_key_block = false;

    for line in raw.lines() {
        if line.contains("BEGIN") && line.contains("PRIVATE KEY") {
            in_private_key_block = true;
            out.push_str("[redacted private key block]\n");
            continue;
        }
        if in_private_key_block {
            if line.contains("END") && line.contains("PRIVATE KEY") {
                in_private_key_block = false;
            }
            continue;
        }
        if line.trim().is_empty() {
            out.push('\n');
            continue;
        }
        // Preserve leading indentation for backtraces while scrubbing tokens.
        let indent_len = line.len() - line.trim_start().len();
        if indent_len > 0 {
            out.push_str(&line[..indent_len]);
        }
        out.push_str(&sanitize_single_line_tokens(&line[indent_len..], None));
        out.push('\n');
    }
    out
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn sanitizes_private_key_blocks_and_secrets() {
        let s = sanitize_detail("-----BEGIN OPENSSH PRIVATE KEY-----\nabcdef");
        assert_eq!(s, "[redacted private key material]");

        let kv = sanitize_detail("auth failed password=supersecret token=abc123 otp=654321");
        assert!(!kv.contains("supersecret"));
        assert!(!kv.contains("abc123"));
        assert!(!kv.contains("654321"));
        assert!(kv.contains("password=[REDACTED]"));
        assert!(kv.contains("token=[REDACTED]"));
        assert!(kv.contains("otp=[REDACTED]"));

        let json_like = sanitize_detail("{\"sudo_password\": \"my-sudo-pw\", \"host\": \"prod\"}");
        assert!(!json_like.contains("my-sudo-pw"));
        assert!(json_like.contains("prod"));

        let bearer = sanitize_detail("Authorization: Bearer eyJhbGciOi.payload.sig");
        assert!(!bearer.contains("eyJhbGciOi"));
    }

    #[test]
    fn preserves_utf8_boundaries_on_long_chinese_details() {
        let long_zh = "连接主 windows 失败：".repeat(300);
        let truncated = sanitize_detail(&long_zh);
        assert!(truncated.ends_with('…'));
        assert!(truncated.len() <= MAX_DETAIL_BYTES + 4);
    }

    #[test]
    fn multiline_scrubber_strips_pem_blocks_and_preserves_backtraces() {
        let raw = "\
2026-12-23 INFO connecting host=prod
-----BEGIN OPENSSH PRIVATE KEY-----
b3BlbnNzaC1rZXktdjEAAAAABG5vbmU=
super-secret-body-line
-----END OPENSSH PRIVATE KEY-----
  at portico_core::ssh::connect (password=leak123)
";
        let scrubbed = sanitize_multiline_log(raw);
        assert!(scrubbed.contains("connecting host=prod"));
        assert!(scrubbed.contains("[redacted private key block]"));
        assert!(!scrubbed.contains("super-secret-body-line"));
        assert!(!scrubbed.contains("leak123"));
        assert!(scrubbed.contains("  at portico_core::ssh::connect"));
    }
}
