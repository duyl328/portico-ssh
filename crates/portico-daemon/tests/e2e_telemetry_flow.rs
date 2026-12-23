#![cfg(unix)]

use portico_core::AppPaths;
use portico_daemon::DaemonServer;
use portico_protocol::{
    DiagExportResult, IpcRequest, IpcResponse, StatsSummaryReport, TelemetryEventInput,
    TelemetryLogEntry,
};
use serde_json::{Value, json};
use tempfile::tempdir;
use tokio::io::{AsyncBufReadExt, AsyncWriteExt, BufReader};
use tokio::net::UnixStream;

async fn rpc(sock: &str, id: u64, method: &str, params: Value) -> IpcResponse {
    let stream = UnixStream::connect(sock).await.unwrap();
    let (r, mut w) = tokio::io::split(stream);
    let mut bytes = serde_json::to_vec(&IpcRequest {
        id,
        method: method.into(),
        params,
    })
    .unwrap();
    bytes.push(b'\n');
    w.write_all(&bytes).await.unwrap();
    w.flush().await.unwrap();
    let mut reader = BufReader::new(r);
    let mut line = String::new();
    reader.read_line(&mut line).await.unwrap();
    serde_json::from_str(&line).unwrap()
}

#[tokio::test]
async fn daemon_records_daily_stats_errors_client_events_and_exports_diag() {
    let dir = tempdir().unwrap();
    let sock = dir.path().join("tel.sock").to_string_lossy().to_string();
    let paths = AppPaths::from_data_dir(dir.path()).with_ipc_override(sock.clone());
    let daemon = DaemonServer::new(paths.clone()).unwrap();
    let task = tokio::spawn(async move { daemon.run().await.unwrap() });

    for _ in 0..30 {
        if std::path::Path::new(&sock).exists() {
            break;
        }
        tokio::time::sleep(std::time::Duration::from_millis(20)).await;
    }

    // 1. Trigger a couple of normal RPCs + 1 failing RPC + 1 client cold-start event.
    assert!(rpc(&sock, 1, "daemon.status", json!({})).await.error.is_none());
    assert!(rpc(&sock, 2, "host.list", json!({})).await.error.is_none());
    assert!(rpc(&sock, 3, "host.get", json!({ "query": "missing-host" })).await.error.is_some());
    let client_ev = TelemetryEventInput {
        kind: "cold_start".into(),
        name: Some("macos".into()),
        level: None,
        host: None,
        duration_ms: Some(145),
        source: Some("macos-app".into()),
        detail: None,
    };
    assert!(
        rpc(&sock, 4, "telemetry.event", serde_json::to_value(client_ev).unwrap())
            .await
            .error
            .is_none()
    );

    // 2. Query live telemetry stats via IPC.
    let stats_resp = rpc(&sock, 5, "telemetry.stats", json!({ "days": 7 })).await;
    let report: StatsSummaryReport = serde_json::from_value(stats_resp.result.unwrap()).unwrap();
    assert!(report.daemon_online);
    assert_eq!(report.aggregate.daemon_starts, 1);
    assert!(report.aggregate.total_rpc_calls >= 4);
    assert_eq!(report.aggregate.total_rpc_errors, 1);
    assert_eq!(report.aggregate.errors_by_code.get("not_found").copied(), Some(1));
    assert_eq!(report.aggregate.client.cold_starts, 1);
    assert_eq!(report.aggregate.client.avg_cold_start_ms(), 145);

    // 3. Query error logs and export a sanitized diagnostic bundle.
    // Give the background log writer a tiny moment to flush the async mpsc channel.
    tokio::time::sleep(std::time::Duration::from_millis(60)).await;
    let logs_resp = rpc(&sock, 6, "telemetry.logs", json!({ "level": "error", "limit": 20 })).await;
    let logs: Vec<TelemetryLogEntry> = serde_json::from_value(logs_resp.result.unwrap()).unwrap();
    assert!(logs.iter().any(|l| l.event == "host.get" && l.error_code.as_deref() == Some("not_found")));

    let diag_out = dir.path().join("exported-diag.json");
    let exp_resp = rpc(
        &sock,
        7,
        "telemetry.export_diag",
        json!({ "output_path": diag_out.to_string_lossy(), "days": 7 }),
    )
    .await;
    let exp: DiagExportResult = serde_json::from_value(exp_resp.result.unwrap()).unwrap();
    assert_eq!(exp.days_included, 1);
    assert_eq!(exp.format.as_deref(), Some("json"));
    assert!(diag_out.is_file());

    let zip_resp = rpc(
        &sock,
        8,
        "telemetry.export_diag",
        json!({
            "days": 7,
            "format": "zip",
            "user_note": "e2e zip check password=secret",
            "client_env": { "os": "test", "dpi": 2.0 }
        }),
    )
    .await;
    let zip_exp: DiagExportResult = serde_json::from_value(zip_resp.result.unwrap()).unwrap();
    assert_eq!(zip_exp.format.as_deref(), Some("zip"));
    assert!(zip_exp.output_path.ends_with(".zip"));
    assert!(zip_exp.files_included >= 3);
    assert!(std::path::Path::new(&zip_exp.output_path).is_file());

    // 4. Clean shutdown flushes stats to disk so offline CLI can read them.
    let _ = rpc(&sock, 9, "daemon.stop", json!({})).await;
    task.await.unwrap();

    let offline = portico_core::telemetry::load_offline_summary(
        &paths.stats_dir(),
        &paths.logs_dir(),
        7,
    );
    assert!(!offline.daemon_online);
    assert_eq!(offline.days.len(), 1);
    assert!(offline.aggregate.total_rpc_calls >= 4);
}
