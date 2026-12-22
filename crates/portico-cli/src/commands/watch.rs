use std::collections::HashSet;
use std::io::{self, BufRead, Write};
use std::time::{Duration, Instant};

use portico_core::AppPaths;
use portico_protocol::{
    ApprovalRecord, JitGrant, KbiChallenge, KbiChallengeReply, PolicyEffect, PolicyScope,
};
use serde_json::{Value, json};
use tokio::sync::mpsc;
use uuid::Uuid;

use crate::client::{CliError, CliResult, IpcClient};
use crate::commands::cmd::{execute_handover, handle_single_prompt};
use crate::commands::policy::{current_unix_secs, extract_revoked_count};
pub use crate::commands::watch_render::{can_grant_jit, render_dashboard};

/// Runtime configuration for `portico approval watch`.
#[derive(Debug, Clone)]
pub struct WatchOptions {
    pub native_dialog: bool,
    pub inline: bool,
    pub interval_ms: u64,
    pub heartbeat_secs: u64,
    pub no_color: bool,
}

impl Default for WatchOptions {
    fn default() -> Self {
        Self {
            native_dialog: false,
            inline: false,
            interval_ms: 900,
            heartbeat_secs: 3,
            no_color: false,
        }
    }
}

/// Snapshot of live approval queue, pending 2FA/OTP challenges, and watcher status.
#[derive(Debug, Clone, Default)]
pub struct WatchSnapshot {
    pub connected: bool,
    pub heartbeat_active: bool,
    pub watcher_id: String,
    pub approvals: Vec<ApprovalRecord>,
    pub kbi_challenges: Vec<KbiChallenge>,
    pub active_jit_count: usize,
    pub status_message: Option<String>,
}

/// Interactive command entered in the headless approval watch dashboard.
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum WatchInputAction {
    Approve { index: usize },
    ApproveJit15m { index: usize },
    Handover { index: usize },
    Reject { index: usize },
    AnswerOtp {
        index: usize,
        inline_code: Option<String>,
    },
    CancelOtp { index: usize },
    RevokeAllJit,
    Refresh,
    Help,
    Quit,
}

/// Parses a single interactive command line entered in `portico approval watch`.
pub fn parse_watch_command(line: &str) -> Result<WatchInputAction, String> {
    let trimmed = line.trim();
    if trimmed.is_empty() {
        return Ok(WatchInputAction::Refresh);
    }
    let parts: Vec<&str> = trimmed.split_whitespace().collect();
    let verb = parts[0].to_ascii_lowercase();

    match verb.as_str() {
        "a" | "approve" => Ok(WatchInputAction::Approve {
            index: parse_optional_index(parts.get(1).copied())?,
        }),
        "j" | "jit" => Ok(WatchInputAction::ApproveJit15m {
            index: parse_optional_index(parts.get(1).copied())?,
        }),
        "h" | "handover" => Ok(WatchInputAction::Handover {
            index: parse_optional_index(parts.get(1).copied())?,
        }),
        "r" | "reject" | "d" | "deny" => Ok(WatchInputAction::Reject {
            index: parse_optional_index(parts.get(1).copied())?,
        }),
        "o" | "otp" | "2fa" => {
            if parts.len() == 1 {
                Ok(WatchInputAction::AnswerOtp {
                    index: 1,
                    inline_code: None,
                })
            } else if parts.len() == 2 {
                if let Ok(idx) = parts[1].parse::<usize>() {
                    if idx >= 1 && parts[1].len() <= 2 {
                        return Ok(WatchInputAction::AnswerOtp {
                            index: idx,
                            inline_code: None,
                        });
                    }
                }
                Ok(WatchInputAction::AnswerOtp {
                    index: 1,
                    inline_code: Some(parts[1].to_string()),
                })
            } else {
                let idx = parse_optional_index(Some(parts[1]))?;
                let code = parts[2..].join(" ");
                Ok(WatchInputAction::AnswerOtp {
                    index: idx,
                    inline_code: Some(code),
                })
            }
        }
        "c" | "cancel-otp" | "cancel-2fa" => Ok(WatchInputAction::CancelOtp {
            index: parse_optional_index(parts.get(1).copied())?,
        }),
        "k" | "revoke-all" | "panic" => Ok(WatchInputAction::RevokeAllJit),
        "l" | "refresh" => Ok(WatchInputAction::Refresh),
        "?" | "help" => Ok(WatchInputAction::Help),
        "q" | "quit" | "exit" => Ok(WatchInputAction::Quit),
        _ => Err(format!(
            "unknown command '{trimmed}'. Use [a] approve, [j] 15m JIT, [h] handover, [r] reject, [o] 2FA OTP, [c] cancel 2FA, [k] revoke-all JIT, [q] quit"
        )),
    }
}

fn parse_optional_index(raw: Option<&str>) -> Result<usize, String> {
    match raw {
        None => Ok(1),
        Some(tok) => {
            let parsed = tok
                .parse::<usize>()
                .map_err(|_| format!("invalid item index '{tok}' (expected positive integer)"))?;
            if parsed == 0 {
                return Err("item index starts at 1".to_string());
            }
            Ok(parsed)
        }
    }
}

/// Sends a watcher heartbeat to `porticod` so L2 countdown auto-approval knows a live reviewer is attached.
pub async fn send_watcher_heartbeat(
    client: &IpcClient,
    watcher_id: &str,
    ttl_secs: u64,
) -> bool {
    client
        .call::<Value>(
            "approval.watcher_heartbeat",
            json!({
                "watcher_id": watcher_id,
                "kind": "cli_watch",
                "pid": std::process::id(),
                "ttl_secs": ttl_secs,
            }),
        )
        .await
        .is_ok()
}

/// Best-effort unregistration when `portico approval watch` exits cleanly.
pub async fn send_watcher_unregister(client: &IpcClient, watcher_id: &str) {
    let _ = client
        .call::<Value>(
            "approval.watcher_unregister",
            json!({ "watcher_id": watcher_id }),
        )
        .await;
}

/// Polls pending approvals, pending KBI 2FA challenges, and active JIT grants from `porticod`.
pub async fn poll_watch_state(
    client: &IpcClient,
    watcher_id: &str,
    heartbeat_active: bool,
) -> WatchSnapshot {
    let approvals = match client
        .call::<Vec<ApprovalRecord>>("approval.list", json!({ "only_pending": true }))
        .await
    {
        Ok(list) => list,
        Err(err) => {
            return WatchSnapshot {
                connected: false,
                heartbeat_active: false,
                watcher_id: watcher_id.to_string(),
                approvals: Vec::new(),
                kbi_challenges: Vec::new(),
                active_jit_count: 0,
                status_message: Some(format!("daemon unavailable: {err}")),
            };
        }
    };

    let kbi_challenges = client
        .call::<Vec<KbiChallenge>>("auth.kbi_list", json!({}))
        .await
        .unwrap_or_default();

    let active_jit_count = client
        .call::<Vec<JitGrant>>("jit.list", json!({ "include_inactive": false }))
        .await
        .map(|v| v.len())
        .unwrap_or(0);

    WatchSnapshot {
        connected: true,
        heartbeat_active,
        watcher_id: watcher_id.to_string(),
        approvals,
        kbi_challenges,
        active_jit_count,
        status_message: None,
    }
}

/// Runs `portico approval watch` in either headless interactive dashboard mode (default) or OS native dialog mode.
pub async fn run_watch(
    client: &IpcClient,
    paths: &AppPaths,
    opts: WatchOptions,
) -> CliResult<()> {
    let watcher_id = format!("cli-watch-{}-{}", std::process::id(), Uuid::new_v4().simple());
    let poll_interval = Duration::from_millis(opts.interval_ms.clamp(250, 10_000));
    let hb_interval = Duration::from_secs(opts.heartbeat_secs.clamp(1, 30));
    let hb_ttl = (opts.heartbeat_secs.clamp(1, 30) * 3).max(10);

    if opts.native_dialog {
        return run_native_dialog_watch(
            client,
            paths,
            &watcher_id,
            opts.inline,
            poll_interval,
            hb_interval,
            hb_ttl,
        )
        .await;
    }

    let use_color = !opts.no_color && std::env::var_os("NO_COLOR").is_none();

    // Dedicated stdin reader with pause/resume handshake so `rpassword` OTP entry
    // and inline SSH handover hold exclusive ownership of stdin without stolen keystrokes.
    let (line_tx, mut line_rx) = mpsc::channel::<Option<String>>(8);
    let (resume_tx, resume_rx) = std::sync::mpsc::channel::<()>();
    std::thread::spawn(move || {
        let stdin = io::stdin();
        loop {
            let mut buf = String::new();
            let read_res = {
                let mut locked = stdin.lock();
                locked.read_line(&mut buf)
            };
            match read_res {
                Ok(0) => {
                    let _ = line_tx.blocking_send(None);
                    break;
                }
                Ok(_) => {
                    if line_tx.blocking_send(Some(buf)).is_err() {
                        break;
                    }
                    if resume_rx.recv().is_err() {
                        break;
                    }
                }
                Err(_) => {
                    let _ = line_tx.blocking_send(None);
                    break;
                }
            }
        }
    });

    let mut heartbeat_active = send_watcher_heartbeat(client, &watcher_id, hb_ttl).await;
    let mut last_hb = Instant::now();
    let mut snapshot = poll_watch_state(client, &watcher_id, heartbeat_active).await;
    let mut last_frame = String::new();
    let mut status_override: Option<String> = None;

    render_frame_if_changed(&snapshot, &mut last_frame, use_color);

    let mut ticker = tokio::time::interval(poll_interval);
    ticker.set_missed_tick_behavior(tokio::time::MissedTickBehavior::Skip);

    loop {
        tokio::select! {
            _ = tokio::signal::ctrl_c() => {
                println!("\nStopping approval watch...");
                break;
            }
            maybe_line = line_rx.recv() => {
                let Some(line) = maybe_line.flatten() else {
                    break;
                };
                match parse_watch_command(&line) {
                    Ok(WatchInputAction::Quit) => {
                        println!("Exiting approval watch.");
                        break;
                    }
                    Ok(WatchInputAction::Help) => {
                        status_override = Some(
                            "Commands: a [n]=approve, j [n]=approve+15m JIT (L2 only), h [n]=terminal handover, r [n]=reject, o [n]=2FA OTP, c [n]=cancel 2FA, k=revoke ALL JIT, l=refresh, q=quit".into()
                        );
                    }
                    Ok(WatchInputAction::Refresh) => {
                        status_override = None;
                    }
                    Ok(action) => {
                        let outcome = execute_watch_action(client, paths, &snapshot, action, opts.inline).await;
                        status_override = Some(outcome);
                    }
                    Err(msg) => {
                        status_override = Some(msg);
                    }
                }
                heartbeat_active = send_watcher_heartbeat(client, &watcher_id, hb_ttl).await;
                last_hb = Instant::now();
                snapshot = poll_watch_state(client, &watcher_id, heartbeat_active).await;
                if status_override.is_some() {
                    snapshot.status_message = status_override.clone();
                }
                last_frame.clear();
                render_frame_if_changed(&snapshot, &mut last_frame, use_color);
                if resume_tx.send(()).is_err() {
                    break;
                }
            }
            _ = ticker.tick() => {
                if last_hb.elapsed() >= hb_interval {
                    heartbeat_active = send_watcher_heartbeat(client, &watcher_id, hb_ttl).await;
                    last_hb = Instant::now();
                }
                let mut next = poll_watch_state(client, &watcher_id, heartbeat_active).await;
                if next.status_message.is_none() {
                    next.status_message = status_override.clone();
                }
                snapshot = next;
                render_frame_if_changed(&snapshot, &mut last_frame, use_color);
            }
        }
    }

    send_watcher_unregister(client, &watcher_id).await;
    Ok(())
}

async fn run_native_dialog_watch(
    client: &IpcClient,
    paths: &AppPaths,
    watcher_id: &str,
    inline: bool,
    poll: Duration,
    hb_interval: Duration,
    hb_ttl: u64,
) -> CliResult<()> {
    let mut seen: HashSet<Uuid> = HashSet::new();
    let _ = send_watcher_heartbeat(client, watcher_id, hb_ttl).await;
    let mut last_hb = Instant::now();
    println!(
        "Portico CLI approval watcher active (mode=native-dialog, watcher_id={watcher_id}). Waiting for AI approval requests... (Ctrl+C to stop)"
    );
    loop {
        if last_hb.elapsed() >= hb_interval {
            let _ = send_watcher_heartbeat(client, watcher_id, hb_ttl).await;
            last_hb = Instant::now();
        }
        let list: Vec<ApprovalRecord> = match client
            .call("approval.list", json!({ "only_pending": true }))
            .await
        {
            Ok(v) => v,
            Err(_) => {
                tokio::select! {
                    _ = tokio::signal::ctrl_c() => break,
                    _ = tokio::time::sleep(poll) => continue,
                }
            }
        };
        let active_ids: HashSet<Uuid> = list.iter().map(|r| r.id).collect();
        seen.retain(|id| active_ids.contains(id));

        for rec in list {
            if seen.insert(rec.id) {
                if let Err(err) =
                    handle_single_prompt(client, paths, &rec, false, inline, false).await
                {
                    eprintln!("Prompt handling error for {}: {err}", rec.id);
                }
            }
        }
        tokio::select! {
            _ = tokio::signal::ctrl_c() => break,
            _ = tokio::time::sleep(poll) => {}
        }
    }
    send_watcher_unregister(client, watcher_id).await;
    Ok(())
}

fn render_frame_if_changed(snapshot: &WatchSnapshot, last_frame: &mut String, use_color: bool) {
    let frame = render_dashboard(snapshot, current_unix_secs(), use_color);
    if frame != *last_frame {
        print!("\n{frame}watch> ");
        let _ = io::stdout().flush();
        *last_frame = frame;
    }
}

pub async fn execute_watch_action(
    client: &IpcClient,
    paths: &AppPaths,
    snapshot: &WatchSnapshot,
    action: WatchInputAction,
    inline: bool,
) -> String {
    match action {
        WatchInputAction::Approve { index } => {
            let Some(rec) = snapshot.approvals.get(index.saturating_sub(1)) else {
                return format!("No pending approval at index #{index}.");
            };
            if rec.effect == PolicyEffect::HandoverOnly {
                return format!(
                    "Approval #{index} on {} is handover_only; use `h {index}` for interactive terminal handover or `r {index}` to reject.",
                    rec.host_name
                );
            }
            match client
                .call::<ApprovalRecord>(
                    "approval.decide",
                    json!({ "id": rec.id, "approve": true }),
                )
                .await
            {
                Ok(updated) => format!("Approved {} on {}.", updated.id, updated.host_name),
                Err(err) => format!("Approve failed: {err}"),
            }
        }
        WatchInputAction::ApproveJit15m { index } => {
            let Some(rec) = snapshot.approvals.get(index.saturating_sub(1)) else {
                return format!("No pending approval at index #{index}.");
            };
            if let Err(reason) = can_grant_jit(rec) {
                return format!("Blocked: {reason} (host={}, risk={:?}).", rec.host_name, rec.risk);
            }
            let grant_res = client
                .call::<JitGrant>(
                    "jit.grant",
                    json!({
                        "scope": PolicyScope::Host { host: rec.host_name.clone() },
                        "ttl_secs": JitGrant::DEFAULT_TTL_SECS,
                        "allowed_paths": Vec::<String>::new(),
                        "source": rec.source,
                        "reason": "15m JIT granted via portico approval watch",
                        "max_writes_per_min": JitGrant::DEFAULT_MAX_WRITES_PER_MIN,
                    }),
                )
                .await;
            let approve_res = client
                .call::<ApprovalRecord>(
                    "approval.decide",
                    json!({ "id": rec.id, "approve": true }),
                )
                .await;
            match (grant_res, approve_res) {
                (Ok(grant), Ok(updated)) => format!(
                    "Approved {} and granted 15m L2 JIT {} on host '{}' (L3/sudo still require explicit approval).",
                    updated.id, grant.id, updated.host_name
                ),
                (Err(g_err), Ok(updated)) => format!(
                    "Approved {} on {}, but JIT grant failed: {g_err}",
                    updated.id, updated.host_name
                ),
                (Ok(grant), Err(a_err)) => format!(
                    "Granted 15m L2 JIT {} on {}, but approving current request failed: {a_err}",
                    grant.id, rec.host_name
                ),
                (Err(g_err), Err(a_err)) => {
                    format!("JIT grant failed ({g_err}) and approval failed ({a_err})")
                }
            }
        }
        WatchInputAction::Handover { index } => {
            let Some(rec) = snapshot.approvals.get(index.saturating_sub(1)) else {
                return format!("No pending approval at index #{index}.");
            };
            match execute_handover(client, paths, rec, inline, false).await {
                Ok(()) => format!("Handed over {} on {} to interactive terminal.", rec.id, rec.host_name),
                Err(err) => format!("Handover failed: {err}"),
            }
        }
        WatchInputAction::Reject { index } => {
            let Some(rec) = snapshot.approvals.get(index.saturating_sub(1)) else {
                return format!("No pending approval at index #{index}.");
            };
            match client
                .call::<ApprovalRecord>(
                    "approval.decide",
                    json!({ "id": rec.id, "approve": false }),
                )
                .await
            {
                Ok(updated) => format!("Rejected {} on {}.", updated.id, updated.host_name),
                Err(err) => format!("Reject failed: {err}"),
            }
        }
        WatchInputAction::AnswerOtp { index, inline_code } => {
            let Some(ch) = snapshot.kbi_challenges.get(index.saturating_sub(1)) else {
                return format!("No pending 2FA/OTP challenge at index #{index}.");
            };
            let responses = match collect_kbi_responses(ch, inline_code).await {
                Ok(r) => r,
                Err(err) => return format!("2FA/OTP input cancelled: {err}"),
            };
            let reply = KbiChallengeReply {
                challenge_id: ch.challenge_id,
                responses,
                cancelled: false,
            };
            let payload = match serde_json::to_value(&reply) {
                Ok(v) => v,
                Err(err) => return format!("Failed to encode 2FA reply: {err}"),
            };
            match client.call::<Value>("auth.kbi_reply", payload).await {
                Ok(_) => format!("Submitted 2FA/OTP response for {} ({}).", ch.host_name, ch.username),
                Err(err) => format!("Failed to submit 2FA/OTP response: {err}"),
            }
        }
        WatchInputAction::CancelOtp { index } => {
            let Some(ch) = snapshot.kbi_challenges.get(index.saturating_sub(1)) else {
                return format!("No pending 2FA/OTP challenge at index #{index}.");
            };
            let reply = KbiChallengeReply {
                challenge_id: ch.challenge_id,
                responses: Vec::new(),
                cancelled: true,
            };
            let payload = serde_json::to_value(&reply).unwrap_or_else(|_| json!({}));
            match client.call::<Value>("auth.kbi_reply", payload).await {
                Ok(_) => format!("Cancelled 2FA/OTP challenge on {}.", ch.host_name),
                Err(err) => format!("Failed to cancel 2FA/OTP challenge: {err}"),
            }
        }
        WatchInputAction::RevokeAllJit => match client.call::<Value>("jit.revoke_all", json!({})).await {
            Ok(resp) => {
                let count = extract_revoked_count(&resp);
                format!("Emergency JIT stop: revoked {count} active grant(s).")
            }
            Err(err) => format!("JIT revoke-all failed: {err}"),
        },
        WatchInputAction::Refresh | WatchInputAction::Help | WatchInputAction::Quit => String::new(),
    }
}

/// Collects user answers for every prompt in a `KbiChallenge`.
/// Secret prompts (`echo == false`) use masked `rpassword` input and are never logged or echoed.
async fn collect_kbi_responses(
    challenge: &KbiChallenge,
    inline_code: Option<String>,
) -> CliResult<Vec<String>> {
    if let Some(code) = inline_code {
        if challenge.prompts.len() <= 1 {
            return Ok(vec![code]);
        }
    }
    let ch = challenge.clone();
    tokio::task::spawn_blocking(move || -> CliResult<Vec<String>> {
        let mut answers = Vec::with_capacity(ch.prompts.len());
        if ch.prompts.is_empty() {
            let val =
                rpassword::prompt_password(format!("  [2FA {}] Verification code: ", ch.host_name))?;
            answers.push(val.trim().to_string());
            return Ok(answers);
        }
        for p in &ch.prompts {
            let label = format!("  [2FA {}] {} ", ch.host_name, p.prompt.trim());
            if p.echo {
                print!("{label}");
                io::stdout().flush()?;
                let mut line = String::new();
                io::stdin().read_line(&mut line)?;
                answers.push(line.trim_end_matches(['\r', '\n']).to_string());
            } else {
                let secret = rpassword::prompt_password(&label)?;
                answers.push(secret.trim_end_matches(['\r', '\n']).to_string());
            }
        }
        Ok(answers)
    })
    .await
    .map_err(|e| CliError::Message(format!("2FA prompt task failed: {e}")))?
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn parses_watch_interactive_commands() {
        assert_eq!(
            parse_watch_command("a").unwrap(),
            WatchInputAction::Approve { index: 1 }
        );
        assert_eq!(
            parse_watch_command("approve 3").unwrap(),
            WatchInputAction::Approve { index: 3 }
        );
        assert_eq!(
            parse_watch_command("j").unwrap(),
            WatchInputAction::ApproveJit15m { index: 1 }
        );
        assert_eq!(
            parse_watch_command("jit 2").unwrap(),
            WatchInputAction::ApproveJit15m { index: 2 }
        );
        assert_eq!(
            parse_watch_command("h 2").unwrap(),
            WatchInputAction::Handover { index: 2 }
        );
        assert_eq!(
            parse_watch_command("r").unwrap(),
            WatchInputAction::Reject { index: 1 }
        );
        assert_eq!(
            parse_watch_command("o").unwrap(),
            WatchInputAction::AnswerOtp {
                index: 1,
                inline_code: None
            }
        );
        assert_eq!(
            parse_watch_command("o 2").unwrap(),
            WatchInputAction::AnswerOtp {
                index: 2,
                inline_code: None
            }
        );
        assert_eq!(
            parse_watch_command("o 1 654321").unwrap(),
            WatchInputAction::AnswerOtp {
                index: 1,
                inline_code: Some("654321".into())
            }
        );
        assert_eq!(
            parse_watch_command("otp 654321").unwrap(),
            WatchInputAction::AnswerOtp {
                index: 1,
                inline_code: Some("654321".into())
            }
        );
        assert_eq!(
            parse_watch_command("c 2").unwrap(),
            WatchInputAction::CancelOtp { index: 2 }
        );
        assert_eq!(parse_watch_command("k").unwrap(), WatchInputAction::RevokeAllJit);
        assert_eq!(parse_watch_command("q").unwrap(), WatchInputAction::Quit);
        assert!(parse_watch_command("a 0").is_err());
        assert!(parse_watch_command("bogus").is_err());
    }
}
