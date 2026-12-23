use std::path::PathBuf;

use clap::{Args, Subcommand};
use portico_core::telemetry::{load_offline_summary, read_logs_from_dir};
use portico_core::{AppPaths, TelemetryHub};
use portico_protocol::{
    DiagExportResult, SshPoolStats, StatsSummaryReport, TelemetryConfig, TelemetryLogEntry,
};
use serde_json::json;

use crate::client::{CliResult, IpcClient};
use crate::output::print_json;

#[derive(Debug, Args)]
pub struct StatsArgs {
    /// Number of recent days to aggregate (1..=30)
    #[arg(long, default_value_t = 7)]
    pub days: usize,

    /// Shortcut for `--days 1` (today only)
    #[arg(long)]
    pub today: bool,
}

#[derive(Debug, Args)]
pub struct DiagArgs {
    #[command(subcommand)]
    pub action: DiagAction,
}

#[derive(Debug, Subcommand)]
pub enum DiagAction {
    /// View recent privacy-sanitized structured logs
    Logs {
        /// Filter by log level (info, warn, error)
        #[arg(long)]
        level: Option<String>,
        /// Target date in YYYY-MM-DD format (defaults to today)
        #[arg(long)]
        date: Option<String>,
        /// Maximum number of log entries to display
        #[arg(long, default_value_t = 30)]
        limit: usize,
    },
    /// Export a sanitized JSON diagnostic bundle (daily stats + recent errors + structured logs)
    Export {
        /// Output file path (defaults to `<data_dir>/portico-diag-<timestamp>.json`)
        #[arg(long, short = 'o')]
        out: Option<PathBuf>,
        /// Number of recent days of stats to include
        #[arg(long, default_value_t = 7)]
        days: usize,
        /// Optional feedback note describing the issue observed
        #[arg(long)]
        note: Option<String>,
    },
    /// View or toggle internal verbose logging (on/off/status)
    Verbose {
        /// "on", "off", or omit to inspect current state
        mode: Option<String>,
    },
    /// Clear all locally stored daily stats and structured logs
    Clear,
}

pub async fn run_stats(args: StatsArgs, paths: &AppPaths, json_out: bool) -> CliResult<()> {
    let days = if args.today { 1 } else { args.days.clamp(1, 30) };
    let client = IpcClient::new(paths.ipc_endpoint());

    let report: StatsSummaryReport = match client
        .call("telemetry.stats", json!({ "days": days }))
        .await
    {
        Ok(live) => live,
        Err(_) => load_offline_summary(&paths.stats_dir(), &paths.logs_dir(), days),
    };

    if json_out {
        print_json(&report)?;
        return Ok(());
    }

    render_stats_human(&report);
    Ok(())
}

pub async fn run_diag(args: DiagArgs, paths: &AppPaths, json_out: bool) -> CliResult<()> {
    let client = IpcClient::new(paths.ipc_endpoint());
    match args.action {
        DiagAction::Logs { level, date, limit } => {
            let entries: Vec<TelemetryLogEntry> = match client
                .call(
                    "telemetry.logs",
                    json!({ "date": date, "level": level, "limit": limit }),
                )
                .await
            {
                Ok(live) => live,
                Err(_) => read_logs_from_dir(
                    &paths.logs_dir(),
                    date.as_deref(),
                    level.as_deref(),
                    limit,
                ),
            };
            if json_out {
                print_json(&entries)?;
                return Ok(());
            }
            if entries.is_empty() {
                println!("No diagnostic log entries found.");
                return Ok(());
            }
            for e in entries {
                let ts = e.ts.format("%H:%M:%S");
                let host = e
                    .host
                    .as_deref()
                    .map(|h| format!(" host={h}"))
                    .unwrap_or_default();
                let dur = e
                    .duration_ms
                    .map(|d| format!(" {d}ms"))
                    .unwrap_or_default();
                let code = e
                    .error_code
                    .as_deref()
                    .map(|c| format!(" [{c}]"))
                    .unwrap_or_default();
                let detail = e
                    .detail
                    .as_deref()
                    .map(|d| format!(" — {d}"))
                    .unwrap_or_default();
                println!(
                    "{ts} {:<5} {:<6} {}{host}{dur}{code}{detail}",
                    e.level.to_ascii_uppercase(),
                    e.category,
                    e.event
                );
            }
            Ok(())
        }
        DiagAction::Export { out, days, note } => {
            let result: DiagExportResult = match client
                .call(
                    "telemetry.export_diag",
                    json!({
                        "output_path": out.as_ref().map(|p| p.to_string_lossy().to_string()),
                        "days": days,
                        "user_note": note
                    }),
                )
                .await
            {
                Ok(res) => res,
                Err(_) => {
                    let hub = TelemetryHub::open(paths.stats_dir(), paths.logs_dir())?;
                    hub.export_diag_bundle(
                        out,
                        days,
                        env!("CARGO_PKG_VERSION"),
                        SshPoolStats::default(),
                        0,
                        note,
                    )?
                }
            };
            if json_out {
                print_json(&result)?;
            } else {
                println!(
                    "Diagnostic bundle exported to: {}\n  format={}, files={}, days={}, recent_errors={}, log_entries={}, size={} B",
                    result.output_path,
                    result.format.as_deref().unwrap_or("zip"),
                    result.files_included,
                    result.days_included,
                    result.recent_errors_included,
                    result.log_entries_included,
                    result.bytes_written
                );
            }
            Ok(())
        }
        DiagAction::Verbose { mode } => {
            let cfg: TelemetryConfig = match mode.as_deref() {
                Some("on") | Some("true") | Some("1") => {
                    let desired = TelemetryConfig {
                        verbose_logging: true,
                    };
                    match client
                        .call("telemetry.config.set", serde_json::to_value(desired)?)
                        .await
                    {
                        Ok(c) => c,
                        Err(_) => {
                            let hub = TelemetryHub::open(paths.stats_dir(), paths.logs_dir())?;
                            hub.set_config(desired)?
                        }
                    }
                }
                Some("off") | Some("false") | Some("0") => {
                    let desired = TelemetryConfig {
                        verbose_logging: false,
                    };
                    match client
                        .call("telemetry.config.set", serde_json::to_value(desired)?)
                        .await
                    {
                        Ok(c) => c,
                        Err(_) => {
                            let hub = TelemetryHub::open(paths.stats_dir(), paths.logs_dir())?;
                            hub.set_config(desired)?
                        }
                    }
                }
                _ => match client.call("telemetry.config.get", json!({})).await {
                    Ok(c) => c,
                    Err(_) => {
                        let hub = TelemetryHub::open(paths.stats_dir(), paths.logs_dir())?;
                        hub.config()
                    }
                },
            };
            if json_out {
                print_json(&cfg)?;
            } else {
                println!(
                    "Internal verbose logging: {}",
                    if cfg.verbose_logging { "ON" } else { "OFF" }
                );
            }
            Ok(())
        }
        DiagAction::Clear => {
            if client.call::<serde_json::Value>("telemetry.clear", json!({})).await.is_err() {
                let hub = TelemetryHub::open(paths.stats_dir(), paths.logs_dir())?;
                hub.clear_all()?;
            }
            if json_out {
                print_json(&json!({ "cleared": true }))?;
            } else {
                println!("Cleared all local Portico telemetry stats and structured logs.");
            }
            Ok(())
        }
    }
}

fn render_stats_human(r: &StatsSummaryReport) {
    let agg = &r.aggregate;
    let err_rate = if agg.total_rpc_calls == 0 {
        0.0
    } else {
        (agg.total_rpc_errors as f64 / agg.total_rpc_calls as f64) * 100.0
    };

    println!(
        "Portico Local Telemetry ({}, {} day(s) present / {} requested)",
        agg.date,
        r.days.len(),
        r.days_requested
    );
    println!(
        "  Daemon   : {} | starts={} | rss={} MB (peak {} MB) | active_tunnels={}",
        if r.daemon_online { "online" } else { "offline" },
        agg.daemon_starts,
        r.live_rss_mb,
        agg.peak_rss_mb,
        r.active_tunnels
    );
    println!(
        "  SSH Pool : reuse_hit_rate={:.1}% (hits={} handshakes={} reconnects={} active={})",
        agg.ssh_pool.hit_rate_pct,
        agg.ssh_pool.reuse_hits,
        agg.ssh_pool.new_handshakes,
        agg.ssh_pool.reconnects,
        r.live_pool.active_sessions
    );
    println!(
        "  RPC      : calls={} | errors={} ({:.1}%) | slow(>=1s)={} | dropped_logs={}",
        agg.total_rpc_calls, agg.total_rpc_errors, err_rate, agg.slow_rpc_calls, agg.dropped_events
    );

    // AI & Token economy summary
    let ai = &agg.ai;
    let total_ai_calls: u64 = ai.calls_by_source.values().sum();
    let ratio_pct = if ai.raw_bytes == 0 {
        0.0
    } else {
        (ai.saved_bytes as f64 / ai.raw_bytes as f64) * 100.0
    };
    println!(
        "  AI/Token : calls={} | compactions={} | saved={} / {} ({:.1}%, ~{} tokens) | spikes={} | pages_read={}",
        total_ai_calls,
        ai.compactions,
        fmt_bytes(ai.saved_bytes),
        fmt_bytes(ai.raw_bytes),
        ratio_pct,
        ai.estimated_tokens_saved,
        ai.spikes_detected,
        ai.output_pages_read
    );
    if !ai.calls_by_source.is_empty() {
        let srcs: Vec<String> = ai
            .calls_by_source
            .iter()
            .map(|(k, v)| format!("{k}={v}"))
            .collect();
        println!("             sources: {}", srcs.join(", "));
    }
    if ai.approvals_pending + ai.approvals_approved + ai.approvals_rejected > 0 {
        println!(
            "             approvals: pending={} approved={} rejected={}",
            ai.approvals_pending, ai.approvals_approved, ai.approvals_rejected
        );
    }

    if agg.client.cold_starts > 0 || agg.client.ui_errors > 0 {
        println!(
            "  Client   : cold_starts={} (avg={}ms max={}ms) | ui_errors={}",
            agg.client.cold_starts,
            agg.client.avg_cold_start_ms(),
            agg.client.max_cold_start_ms,
            agg.client.ui_errors
        );
    }

    if !agg.methods.is_empty() {
        println!("\nTop RPC Methods (by calls):");
        let mut methods: Vec<_> = agg.methods.iter().collect();
        methods.sort_by(|a, b| b.1.calls.cmp(&a.1.calls));
        for (name, m) in methods.into_iter().take(8) {
            println!(
                "  {:<24} calls={:<5} err={:<3} avg={:<4}ms p50={:<4}ms p95={:<4}ms max={}ms",
                name,
                m.calls,
                m.errors,
                m.latency.avg_ms(),
                m.latency.p50_ms,
                m.latency.p95_ms,
                m.latency.max_ms
            );
        }
    }

    if !agg.hosts.is_empty() {
        println!("\nHost Health & Latency:");
        for (host, h) in &agg.hosts {
            let err_note = h
                .last_error
                .as_deref()
                .map(|e| format!(" | last_err={e}"))
                .unwrap_or_default();
            println!(
                "  {:<18} probes={:<4} err={:<3} avg={:<4}ms max={:<4}ms execs={:<4} connects={}{err_note}",
                host,
                h.probes,
                h.probe_errors,
                h.avg_probe_ms(),
                h.max_probe_ms,
                h.execs,
                h.connects
            );
        }
    }

    if !agg.errors_by_code.is_empty() {
        println!("\nErrors by Code:");
        let mut errs: Vec<_> = agg.errors_by_code.iter().collect();
        errs.sort_by(|a, b| b.1.cmp(a.1));
        for (code, cnt) in errs.into_iter().take(8) {
            println!("  {:<24} {}", code, cnt);
        }
    }

    println!("\nLocal storage: stats={} | logs={}", r.stats_dir, r.logs_dir);
}

fn fmt_bytes(b: u64) -> String {
    if b >= 1024 * 1024 {
        format!("{:.1} MiB", b as f64 / (1024.0 * 1024.0))
    } else if b >= 1024 {
        format!("{:.1} KiB", b as f64 / 1024.0)
    } else {
        format!("{b} B")
    }
}
