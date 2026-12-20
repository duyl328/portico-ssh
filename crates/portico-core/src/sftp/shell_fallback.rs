use std::time::Duration;

use chrono::{DateTime, Datelike, NaiveDate, NaiveDateTime, TimeZone, Utc};
use portico_protocol::{Host, RemoteFileEntry, SftpListResult, SftpStatResult};

use crate::sftp::ops::exec_on_resolved_host;
use crate::sftp::wire::{join_remote_path, normalize_remote_path, shell_escape};
use crate::ssh::{ResolvedAuth, SshSessionPool};
use crate::{CoreError, CoreResult};

const FALLBACK_TIMEOUT: Duration = Duration::from_secs(20);

/// Detects SFTP subsystem unavailability (e.g. OpenWrt / Dropbear routers without `openssh-sftp-server`).
pub fn is_sftp_subsystem_missing(err: &CoreError) -> bool {
    match err {
        CoreError::Ssh(msg) => {
            let lower = msg.to_lowercase();
            lower.contains("does not support sftp subsystem")
                || lower.contains("sftp channel closed unexpectedly")
                || lower.contains("sftp subsystem")
        }
        _ => false,
    }
}

pub async fn shell_realpath(
    host: &Host,
    pool: &SshSessionPool,
    auth: &ResolvedAuth,
    path: &str,
) -> CoreResult<String> {
    let trimmed = path.trim();
    let cmd = if trimmed.is_empty() || trimmed == "." {
        "pwd".to_string()
    } else {
        let esc = shell_escape(trimmed);
        format!(
            "if [ -d {esc} ]; then cd -- {esc} && pwd; else readlink -f {esc} 2>/dev/null || printf '%s\\n' {esc}; fi"
        )
    };
    let out = exec_on_resolved_host(host, pool, auth, &cmd, FALLBACK_TIMEOUT).await?;
    let line = out.stdout.lines().next().unwrap_or("/").trim();
    Ok(normalize_remote_path(line))
}

pub async fn shell_list_dir(
    host: &Host,
    pool: &SshSessionPool,
    auth: &ResolvedAuth,
    path: Option<&str>,
) -> CoreResult<SftpListResult> {
    let requested = path
        .map(str::trim)
        .filter(|s| !s.is_empty())
        .or_else(|| host.profile.work_dir.as_deref().map(str::trim).filter(|s| !s.is_empty()))
        .unwrap_or(".");

    let esc = shell_escape(requested);
    // Portable across OpenWrt BusyBox, GNU coreutils, and macOS/BSD.
    // Outputs:
    //   __PORTICO_PWD__:/canonical/path
    //   __PORTICO_DIRLINKS__:name1\nname2 (symlinks that point to directories)
    //   __PORTICO_LS__
    //   <ls -la output>
    let cmd = format!(
        "target={esc}; \
         if [ -d \"$target\" ]; then cd -- \"$target\" 2>/dev/null || exit 2; \
         elif [ \"$target\" = \".\" ]; then cd; \
         else echo '__PORTICO_NOTFOUND__' >&2; exit 2; fi; \
         canon=$(pwd); \
         printf '__PORTICO_PWD__:%s\\n' \"$canon\"; \
         for f in * .*; do \
           [ \"$f\" = \".\" ] || [ \"$f\" = \"..\" ] || [ ! -L \"$f\" ] && continue; \
           [ -d \"$f\" ] && printf '__PORTICO_DIRLINK__:%s\\n' \"$f\"; \
         done; \
         printf '__PORTICO_LS__\\n'; \
         (ls -la --full-time 2>/dev/null || ls -la -e 2>/dev/null || ls -la)"
    );

    let out = exec_on_resolved_host(host, pool, auth, &cmd, FALLBACK_TIMEOUT).await?;
    if out.exit_code.unwrap_or(0) != 0 && !out.stdout.contains("__PORTICO_LS__") {
        let msg = out.stderr.trim();
        if msg.contains("__PORTICO_NOTFOUND__") {
            return Err(CoreError::NotFound(requested.to_string()));
        }
        return Err(CoreError::Ssh(if msg.is_empty() {
            format!("cannot list '{requested}'")
        } else {
            msg.to_string()
        }));
    }

    let (canonical, entries) = parse_shell_list_output(&out.stdout, requested);
    Ok(SftpListResult {
        host_id: host.id,
        path: canonical.clone(),
        canonical_path: canonical,
        entries,
        fetched_at: Utc::now(),
        transport_mode: "shell_fallback".to_string(),
    })
}

pub async fn shell_stat(
    host: &Host,
    pool: &SshSessionPool,
    auth: &ResolvedAuth,
    path: &str,
) -> CoreResult<SftpStatResult> {
    let norm = normalize_remote_path(path);
    let esc = shell_escape(&norm);
    let cmd = format!(
        "(ls -ld --full-time -- {esc} 2>/dev/null || ls -ld -e -- {esc} 2>/dev/null || ls -ld -- {esc})"
    );
    let out = exec_on_resolved_host(host, pool, auth, &cmd, FALLBACK_TIMEOUT).await?;
    if out.exit_code.unwrap_or(0) != 0 {
        return Err(CoreError::NotFound(norm));
    }
    let line = out
        .stdout
        .lines()
        .find(|l| !l.trim().is_empty())
        .ok_or_else(|| CoreError::NotFound(norm.clone()))?;

    let mut entry = parse_ls_line(line, &norm, true)
        .ok_or_else(|| CoreError::Ssh(format!("failed to parse stat output for '{norm}'")))?;
    entry.path = norm.clone();
    entry.name = norm
        .rsplit('/')
        .next()
        .filter(|s| !s.is_empty())
        .unwrap_or("/")
        .to_string();

    Ok(SftpStatResult {
        host_id: host.id,
        entry,
    })
}

pub async fn shell_mkdir(
    host: &Host,
    pool: &SshSessionPool,
    auth: &ResolvedAuth,
    path: &str,
) -> CoreResult<()> {
    let esc = shell_escape(&normalize_remote_path(path));
    run_checked_shell(host, pool, auth, &format!("mkdir -p -- {esc}")).await
}

pub async fn shell_create_file(
    host: &Host,
    pool: &SshSessionPool,
    auth: &ResolvedAuth,
    path: &str,
) -> CoreResult<()> {
    let esc = shell_escape(&normalize_remote_path(path));
    run_checked_shell(host, pool, auth, &format!("touch -- {esc} 2>/dev/null || : >> {esc}")).await
}

pub async fn shell_rename(
    host: &Host,
    pool: &SshSessionPool,
    auth: &ResolvedAuth,
    old_path: &str,
    new_path: &str,
) -> CoreResult<()> {
    let o = shell_escape(&normalize_remote_path(old_path));
    let n = shell_escape(&normalize_remote_path(new_path));
    run_checked_shell(host, pool, auth, &format!("mv -f -- {o} {n}")).await
}

pub async fn shell_delete(
    host: &Host,
    pool: &SshSessionPool,
    auth: &ResolvedAuth,
    paths: &[String],
) -> CoreResult<usize> {
    let mut escaped = Vec::with_capacity(paths.len());
    for p in paths {
        let norm = normalize_remote_path(p);
        if norm == "/" {
            return Err(CoreError::InvalidInput("refusing to delete root '/'".into()));
        }
        escaped.push(shell_escape(&norm));
    }
    if escaped.is_empty() {
        return Ok(0);
    }
    let cmd = format!("rm -rf -- {}", escaped.join(" "));
    run_checked_shell(host, pool, auth, &cmd).await?;
    Ok(paths.len())
}

pub async fn shell_chmod(
    host: &Host,
    pool: &SshSessionPool,
    auth: &ResolvedAuth,
    path: &str,
    octal_mode: &str,
) -> CoreResult<String> {
    let clean = octal_mode.trim().trim_start_matches("0o").trim_start_matches('0');
    let parsed = u32::from_str_radix(if clean.is_empty() { "0" } else { clean }, 8)
        .map_err(|_| CoreError::InvalidInput(format!("invalid octal mode '{octal_mode}'")))?;
    if parsed > 0o7777 {
        return Err(CoreError::InvalidInput(format!(
            "mode '{octal_mode}' out of valid POSIX range"
        )));
    }
    let norm = normalize_remote_path(path);
    let oct_str = format!("{parsed:04o}");
    let cmd = format!("chmod {oct_str} -- {}", shell_escape(&norm));
    run_checked_shell(host, pool, auth, &cmd).await?;
    Ok(crate::sftp::wire::format_mode_permissions(0o100000 | parsed))
}

pub async fn shell_symlink(
    host: &Host,
    pool: &SshSessionPool,
    auth: &ResolvedAuth,
    target_path: &str,
    link_path: &str,
) -> CoreResult<()> {
    let t = shell_escape(target_path.trim());
    let l = shell_escape(&normalize_remote_path(link_path));
    run_checked_shell(host, pool, auth, &format!("ln -s -- {t} {l}")).await
}

pub async fn shell_readlink(
    host: &Host,
    pool: &SshSessionPool,
    auth: &ResolvedAuth,
    path: &str,
) -> CoreResult<(String, String)> {
    let norm = normalize_remote_path(path);
    let esc = shell_escape(&norm);
    let cmd = format!(
        "t=$(readlink {esc} 2>/dev/null); \
         r=$(readlink -f {esc} 2>/dev/null || printf '%s' \"$t\"); \
         printf '%s\\n%s\\n' \"$t\" \"$r\""
    );
    let out = exec_on_resolved_host(host, pool, auth, &cmd, FALLBACK_TIMEOUT).await?;
    let mut lines = out.stdout.lines();
    let target = lines.next().unwrap_or("").trim().to_string();
    let resolved = lines.next().unwrap_or(&target).trim().to_string();
    if target.is_empty() {
        return Err(CoreError::NotFound(norm));
    }
    let final_resolved = if resolved.is_empty() {
        target.clone()
    } else {
        resolved
    };
    Ok((target, final_resolved))
}

async fn run_checked_shell(
    host: &Host,
    pool: &SshSessionPool,
    auth: &ResolvedAuth,
    cmd: &str,
) -> CoreResult<()> {
    let out = exec_on_resolved_host(host, pool, auth, cmd, FALLBACK_TIMEOUT).await?;
    if out.exit_code.unwrap_or(0) != 0 {
        let err = out.stderr.trim();
        return Err(CoreError::Ssh(if err.is_empty() {
            format!("remote command failed (exit {:?})", out.exit_code)
        } else {
            err.to_string()
        }));
    }
    Ok(())
}

// MARK: - Portable `ls -la` Parser (BusyBox / GNU / BSD)
fn parse_shell_list_output(stdout: &str, fallback_dir: &str) -> (String, Vec<RemoteFileEntry>) {
    let mut canonical = normalize_remote_path(fallback_dir);
    let mut dir_links = std::collections::HashSet::new();
    let mut in_ls = false;
    let mut entries = Vec::new();

    for line in stdout.lines() {
        if !in_ls {
            if let Some(pwd) = line.strip_prefix("__PORTICO_PWD__:") {
                canonical = normalize_remote_path(pwd.trim());
            } else if let Some(dl) = line.strip_prefix("__PORTICO_DIRLINK__:") {
                dir_links.insert(dl.to_string());
            } else if line.trim() == "__PORTICO_LS__" {
                in_ls = true;
            }
            continue;
        }
        let trimmed = line.trim();
        if trimmed.is_empty() || trimmed.starts_with("total ") {
            continue;
        }
        if let Some(mut entry) = parse_ls_line(line, &canonical, false) {
            if entry.name == "." || entry.name == ".." {
                continue;
            }
            if entry.is_symlink && dir_links.contains(&entry.name) {
                entry.is_dir = true;
            }
            entries.push(entry);
        }
    }

    (canonical, entries)
}

/// Parses one line of `ls -la` across BusyBox, GNU `--full-time`, BSD `-e`, and standard POSIX formats.
fn parse_ls_line(line: &str, parent_dir: &str, is_stat: bool) -> Option<RemoteFileEntry> {
    // Expect mode string like `drwxr-xr-x`, `-rw-r--r--`, `lrwxrwxrwx`, `crw-rw-rw-`
    let first_char = line.chars().next()?;
    if !matches!(first_char, '-' | 'd' | 'l' | 'c' | 'b' | 'p' | 's') {
        return None;
    }

    // Split leading fixed columns while preserving original spacing in the filename tail.
    let bytes = line.as_bytes();
    let mut tokens: Vec<(&str, usize)> = Vec::new();
    let mut i = 0;
    while i < bytes.len() {
        while i < bytes.len() && bytes[i].is_ascii_whitespace() {
            i += 1;
        }
        if i >= bytes.len() {
            break;
        }
        let start = i;
        while i < bytes.len() && !bytes[i].is_ascii_whitespace() {
            i += 1;
        }
        tokens.push((&line[start..i], start));
        if tokens.len() >= 10 {
            break;
        }
    }

    if tokens.len() < 8 {
        return None;
    }

    let raw_perms = tokens[0].0;
    let permissions: String = raw_perms.chars().take(10).collect();
    let owner = tokens[2].0.to_string();
    let group = tokens[3].0.to_string();

    // Device nodes (`c`/`b`) have `major, minor` instead of single size token -> skip size index by 1
    let (size_bytes, date_idx) = if matches!(first_char, 'c' | 'b') && tokens[4].0.ends_with(',') {
        (0u64, 6usize)
    } else {
        (tokens[4].0.parse::<u64>().unwrap_or(0), 5usize)
    };

    if tokens.len() <= date_idx + 2 {
        return None;
    }

    // Detect timestamp format:
    // 1. GNU / BusyBox `--full-time`: `2026-12-20 13:30:05 +0800` (3 tokens) or `2026-12-20 13:30:05` (2 tokens)
    // 2. macOS/BSD `-e`: `Dec 20 13:30:05 2026` (4 tokens)
    // 3. Standard POSIX `ls -la`: `Dec 20 13:30` or `Dec 20  2025` (3 tokens)
    let (modified_at, name_token_idx) = if tokens[date_idx].0.len() == 10
        && tokens[date_idx].0.as_bytes().get(4) == Some(&b'-')
    {
        let date_str = tokens[date_idx].0;
        let time_str = tokens.get(date_idx + 1).map(|t| t.0).unwrap_or("00:00:00");
        let has_tz = tokens
            .get(date_idx + 2)
            .map(|t| t.0.starts_with('+') || t.0.starts_with('-'))
            .unwrap_or(false);
        let dt = parse_iso_ls_datetime(date_str, time_str);
        (dt, date_idx + if has_tz { 3 } else { 2 })
    } else if tokens.get(date_idx + 2).map(|t| t.0.matches(':').count() == 2).unwrap_or(false)
        && tokens.get(date_idx + 3).and_then(|t| t.0.parse::<i32>().ok()).is_some()
    {
        // BSD `ls -la -e`: `Dec 20 13:30:05 2026`
        let dt = parse_bsd_full_date(
            tokens[date_idx].0,
            tokens[date_idx + 1].0,
            tokens[date_idx + 2].0,
            tokens[date_idx + 3].0,
        );
        (dt, date_idx + 4)
    } else {
        // Standard POSIX: `Dec 20 13:30` or `Dec 20 2025`
        let dt = parse_posix_ls_date(
            tokens[date_idx].0,
            tokens[date_idx + 1].0,
            tokens[date_idx + 2].0,
        );
        (dt, date_idx + 3)
    };

    let name_start = tokens.get(name_token_idx)?.1;
    let raw_name_tail = line[name_start..].trim_end_matches('\r');
    if raw_name_tail.is_empty() {
        return None;
    }

    let is_symlink = first_char == 'l';
    let is_dir = first_char == 'd';
    let (name, symlink_target) = if is_symlink {
        if let Some((lhs, rhs)) = raw_name_tail.split_once(" -> ") {
            (lhs.to_string(), Some(rhs.to_string()))
        } else {
            (raw_name_tail.to_string(), None)
        }
    } else {
        (raw_name_tail.to_string(), None)
    };

    let full_path = if is_stat {
        parent_dir.to_string()
    } else {
        join_remote_path(parent_dir, &name)
    };

    Some(RemoteFileEntry {
        name,
        path: full_path,
        is_dir,
        is_symlink,
        symlink_target,
        permissions: permissions.clone(),
        mode: parse_symbolic_mode(&permissions),
        size_bytes,
        modified_at,
        owner,
        group,
    })
}

fn parse_symbolic_mode(sym: &str) -> u32 {
    let chars: Vec<char> = sym.chars().collect();
    if chars.len() < 10 {
        return 0o100644;
    }
    let ftype = match chars[0] {
        'd' => 0o040000,
        'l' => 0o120000,
        _ => 0o100000,
    };
    let triad = |r: char, w: char, x: char| -> u32 {
        (if r == 'r' { 4 } else { 0 })
            + (if w == 'w' { 2 } else { 0 })
            + (if matches!(x, 'x' | 's' | 't') { 1 } else { 0 })
    };
    let u = triad(chars[1], chars[2], chars[3]);
    let g = triad(chars[4], chars[5], chars[6]);
    let o = triad(chars[7], chars[8], chars[9]);
    ftype | (u << 6) | (g << 3) | o
}

fn parse_iso_ls_datetime(date_str: &str, time_str: &str) -> Option<DateTime<Utc>> {
    let clean_time = time_str.split('.').next().unwrap_or(time_str);
    let combined = format!("{date_str} {clean_time}");
    NaiveDateTime::parse_from_str(&combined, "%Y-%m-%d %H:%M:%S")
        .ok()
        .map(|ndt| Utc.from_utc_datetime(&ndt))
}

fn month_num(abbr: &str) -> Option<u32> {
    match abbr.to_ascii_lowercase().as_str() {
        "jan" => Some(1),
        "feb" => Some(2),
        "mar" => Some(3),
        "apr" => Some(4),
        "may" => Some(5),
        "jun" => Some(6),
        "jul" => Some(7),
        "aug" => Some(8),
        "sep" => Some(9),
        "oct" => Some(10),
        "nov" => Some(11),
        "dec" => Some(12),
        _ => None,
    }
}

fn parse_bsd_full_date(mon: &str, day: &str, hms: &str, year: &str) -> Option<DateTime<Utc>> {
    let m = month_num(mon)?;
    let d: u32 = day.parse().ok()?;
    let y: i32 = year.parse().ok()?;
    let parts: Vec<u32> = hms.split(':').filter_map(|p| p.parse().ok()).collect();
    if parts.len() != 3 {
        return None;
    }
    let date = NaiveDate::from_ymd_opt(y, m, d)?;
    let ndt = date.and_hms_opt(parts[0], parts[1], parts[2])?;
    Some(Utc.from_utc_datetime(&ndt))
}

fn parse_posix_ls_date(mon: &str, day: &str, time_or_year: &str) -> Option<DateTime<Utc>> {
    let m = month_num(mon)?;
    let d: u32 = day.parse().ok()?;
    if let Some((hh, mm)) = time_or_year.split_once(':') {
        let year = Utc::now().year();
        let date = NaiveDate::from_ymd_opt(year, m, d)?;
        let ndt = date.and_hms_opt(hh.parse().ok()?, mm.parse().ok()?, 0)?;
        Some(Utc.from_utc_datetime(&ndt))
    } else if let Ok(year) = time_or_year.parse::<i32>() {
        let date = NaiveDate::from_ymd_opt(year, m, d)?;
        let ndt = date.and_hms_opt(0, 0, 0)?;
        Some(Utc.from_utc_datetime(&ndt))
    } else {
        None
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn parses_openwrt_busybox_and_gnu_ls_outputs() {
        let sample = "\
__PORTICO_PWD__:/root
__PORTICO_DIRLINK__:etc_link
__PORTICO_LS__
drwxr-xr-x    1 root     root           0 Dec 20 13:30 .
drwxr-xr-x    1 root     root           0 Jan  1  1970 ..
drwxr-xr-x    2 root     root        4096 2026-12-20 13:30:05 +0800 scripts
-rw-r--r--    1 root     root        1280 Dec 20 12:15 my config.yaml
lrwxrwxrwx    1 root     root           4 Dec 20 10:00 etc_link -> /etc
";
        let (canon, entries) = parse_shell_list_output(sample, "/root");
        assert_eq!(canon, "/root");
        assert_eq!(entries.len(), 3);
        assert_eq!(entries[0].name, "scripts");
        assert!(entries[0].is_dir);
        assert_eq!(entries[1].name, "my config.yaml");
        assert_eq!(entries[1].size_bytes, 1280);
        assert_eq!(entries[2].name, "etc_link");
        assert!(entries[2].is_symlink);
        assert!(entries[2].is_dir);
        assert_eq!(entries[2].symlink_target.as_deref(), Some("/etc"));
    }
}
