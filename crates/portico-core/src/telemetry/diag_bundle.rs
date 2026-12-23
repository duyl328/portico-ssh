use std::fs;
use std::io::Write;
use std::path::{Path, PathBuf};

use chrono::{Duration, Local, Utc};
use flate2::write::DeflateEncoder;
use flate2::{Compression, Crc};
use portico_protocol::{
    DiagExportResult, PROTOCOL_VERSION, SshPoolStats, StatsSummaryReport, TelemetryLogEntry,
};
use serde_json::{Value, json};

use crate::CoreResult;
use crate::paths::atomic_write_file;
use crate::telemetry::file_tracing::{PANICS_LOG_NAME, TRACE_LOG_PREFIX, TRACE_LOG_SUFFIX};
use crate::telemetry::sanitize::{sanitize_detail, sanitize_multiline_log};

const MAX_RAW_LOG_TAIL_BYTES: usize = 4 * 1024 * 1024; // 4 MiB per log file inside zip
const MAX_CRASH_TAIL_BYTES: usize = 2 * 1024 * 1024; // 2 MiB for crash/panic logs

pub struct DiagExportOptions {
    pub output_path: Option<PathBuf>,
    pub days: usize,
    pub daemon_version: String,
    pub live_pool: SshPoolStats,
    pub active_tunnels: usize,
    pub user_note: Option<String>,
    /// `"zip"` (default unless `output_path` ends with `.json`) or `"json"`.
    pub format: Option<String>,
    /// Optional client environment snapshot (macOS / Windows OS, DPI, versions, etc.).
    pub client_env: Option<Value>,
}

/// Pure-Rust ZIP writer using `flate2` Deflate + IEEE CRC32 (zero extra crate dependencies).
struct ZipBuilder {
    buf: Vec<u8>,
    entries: Vec<ZipCentralEntry>,
}

struct ZipCentralEntry {
    name: Vec<u8>,
    crc32: u32,
    compressed_size: u32,
    uncompressed_size: u32,
    local_header_offset: u32,
}

impl ZipBuilder {
    fn new() -> Self {
        Self {
            buf: Vec::with_capacity(64 * 1024),
            entries: Vec::new(),
        }
    }

    fn add_file(&mut self, name: &str, data: &[u8]) -> CoreResult<()> {
        let name_bytes = name.as_bytes().to_vec();
        let mut crc = Crc::new();
        crc.update(data);
        let crc32 = crc.sum();

        let mut encoder = DeflateEncoder::new(Vec::new(), Compression::default());
        encoder.write_all(data)?;
        let compressed = encoder.finish()?;

        let local_header_offset = self.buf.len() as u32;
        let uncompressed_size = data.len() as u32;
        let compressed_size = compressed.len() as u32;

        // Local file header (30 bytes)
        self.buf.extend_from_slice(&0x0403_4b50u32.to_le_bytes()); // signature
        self.buf.extend_from_slice(&20u16.to_le_bytes()); // version needed (2.0)
        self.buf.extend_from_slice(&0x0800u16.to_le_bytes()); // UTF-8 filename flag
        self.buf.extend_from_slice(&8u16.to_le_bytes()); // compression method: Deflate
        self.buf.extend_from_slice(&0u16.to_le_bytes()); // mod time
        self.buf.extend_from_slice(&0u16.to_le_bytes()); // mod date
        self.buf.extend_from_slice(&crc32.to_le_bytes());
        self.buf.extend_from_slice(&compressed_size.to_le_bytes());
        self.buf.extend_from_slice(&uncompressed_size.to_le_bytes());
        self.buf
            .extend_from_slice(&(name_bytes.len() as u16).to_le_bytes());
        self.buf.extend_from_slice(&0u16.to_le_bytes()); // extra len
        self.buf.extend_from_slice(&name_bytes);
        self.buf.extend_from_slice(&compressed);

        self.entries.push(ZipCentralEntry {
            name: name_bytes,
            crc32,
            compressed_size,
            uncompressed_size,
            local_header_offset,
        });
        Ok(())
    }

    fn finish(mut self) -> Vec<u8> {
        let central_dir_offset = self.buf.len() as u32;
        for e in &self.entries {
            // Central directory file header (46 bytes)
            self.buf.extend_from_slice(&0x0201_4b50u32.to_le_bytes()); // signature
            self.buf.extend_from_slice(&20u16.to_le_bytes()); // version made by
            self.buf.extend_from_slice(&20u16.to_le_bytes()); // version needed
            self.buf.extend_from_slice(&0x0800u16.to_le_bytes()); // UTF-8 flag
            self.buf.extend_from_slice(&8u16.to_le_bytes()); // Deflate
            self.buf.extend_from_slice(&0u16.to_le_bytes()); // mod time
            self.buf.extend_from_slice(&0u16.to_le_bytes()); // mod date
            self.buf.extend_from_slice(&e.crc32.to_le_bytes());
            self.buf.extend_from_slice(&e.compressed_size.to_le_bytes());
            self.buf
                .extend_from_slice(&e.uncompressed_size.to_le_bytes());
            self.buf
                .extend_from_slice(&(e.name.len() as u16).to_le_bytes());
            self.buf.extend_from_slice(&0u16.to_le_bytes()); // extra len
            self.buf.extend_from_slice(&0u16.to_le_bytes()); // comment len
            self.buf.extend_from_slice(&0u16.to_le_bytes()); // disk number start
            self.buf.extend_from_slice(&0u16.to_le_bytes()); // internal attrs
            self.buf.extend_from_slice(&0u32.to_le_bytes()); // external attrs
            self.buf
                .extend_from_slice(&e.local_header_offset.to_le_bytes());
            self.buf.extend_from_slice(&e.name);
        }
        let central_dir_size = (self.buf.len() as u32) - central_dir_offset;
        let count = self.entries.len() as u16;

        // End of central directory record (22 bytes)
        self.buf.extend_from_slice(&0x0605_4b50u32.to_le_bytes());
        self.buf.extend_from_slice(&0u16.to_le_bytes()); // disk number
        self.buf.extend_from_slice(&0u16.to_le_bytes()); // start disk
        self.buf.extend_from_slice(&count.to_le_bytes());
        self.buf.extend_from_slice(&count.to_le_bytes());
        self.buf.extend_from_slice(&central_dir_size.to_le_bytes());
        self.buf
            .extend_from_slice(&central_dir_offset.to_le_bytes());
        self.buf.extend_from_slice(&0u16.to_le_bytes()); // comment len
        self.buf
    }
}

pub fn should_use_json_format(format: Option<&str>, output_path: Option<&Path>) -> bool {
    if let Some(fmt) = format {
        return fmt.eq_ignore_ascii_case("json");
    }
    output_path
        .and_then(|p| p.extension())
        .and_then(|e| e.to_str())
        .map(|ext| ext.eq_ignore_ascii_case("json"))
        .unwrap_or(false)
}

pub fn write_diag_json(
    stats_dir: &Path,
    summary: &StatsSummaryReport,
    recent_logs: &[TelemetryLogEntry],
    recent_errors: &[TelemetryLogEntry],
    verbose_logging: bool,
    opts: &DiagExportOptions,
) -> CoreResult<DiagExportResult> {
    let sanitized_note = opts
        .user_note
        .as_deref()
        .map(sanitize_detail)
        .filter(|n| !n.is_empty());

    let target = opts.output_path.clone().unwrap_or_else(|| {
        let stamp = Local::now().format("%Y%m%d-%H%M%S");
        stats_dir
            .parent()
            .unwrap_or(stats_dir)
            .join(format!("portico-diag-{stamp}.json"))
    });

    let payload = json!({
        "schema": "portico.diag.v2",
        "exported_at": Utc::now(),
        "daemon_version": opts.daemon_version,
        "protocol_version": PROTOCOL_VERSION,
        "os": std::env::consts::OS,
        "arch": std::env::consts::ARCH,
        "pid": std::process::id(),
        "verbose_logging": verbose_logging,
        "user_note": sanitized_note,
        "client_env": opts.client_env,
        "privacy_note": "Sanitized local telemetry only; contains no private keys, passwords, tokens, or file contents.",
        "recent_errors": recent_errors,
        "summary": summary,
        "recent_logs": recent_logs,
    });
    let bytes = serde_json::to_vec_pretty(&payload)?;
    atomic_write_file(&target, &bytes, true)?;

    Ok(DiagExportResult {
        output_path: target.to_string_lossy().to_string(),
        days_included: summary.days.len(),
        log_entries_included: recent_logs.len(),
        recent_errors_included: recent_errors.len(),
        bytes_written: bytes.len() as u64,
        files_included: 1,
        format: Some("json".into()),
    })
}

pub fn write_diag_zip(
    stats_dir: &Path,
    logs_dir: &Path,
    summary: &StatsSummaryReport,
    recent_logs: &[TelemetryLogEntry],
    recent_errors: &[TelemetryLogEntry],
    verbose_logging: bool,
    opts: &DiagExportOptions,
) -> CoreResult<DiagExportResult> {
    let sanitized_note = opts
        .user_note
        .as_deref()
        .map(sanitize_detail)
        .filter(|n| !n.is_empty());

    let target = opts.output_path.clone().unwrap_or_else(|| {
        let stamp = Local::now().format("%Y%m%d-%H%M%S");
        stats_dir
            .parent()
            .unwrap_or(stats_dir)
            .join(format!("portico-diag-{stamp}.zip"))
    });

    let mut zip = ZipBuilder::new();
    let mut included_files: Vec<Value> = Vec::new();

    // 1. Summary & recent errors
    let summary_bytes = serde_json::to_vec_pretty(summary)?;
    zip.add_file("summary.json", &summary_bytes)?;
    included_files.push(json!({ "name": "summary.json", "bytes": summary_bytes.len() }));

    let errors_bytes = serde_json::to_vec_pretty(recent_errors)?;
    zip.add_file("recent_errors.json", &errors_bytes)?;
    included_files.push(json!({ "name": "recent_errors.json", "bytes": errors_bytes.len() }));

    // 2. Collect last 2 days of structured JSONL & tracing logs + crash/panic logs (all scrubbed!)
    let today = Local::now().date_naive();
    let dates = [
        (today - Duration::days(1)).format("%Y-%m-%d").to_string(),
        today.format("%Y-%m-%d").to_string(),
    ];

    let mut candidate_logs: Vec<(String, usize)> = Vec::new();
    for d in &dates {
        candidate_logs.push((format!("porticod-{d}.jsonl"), MAX_RAW_LOG_TAIL_BYTES));
        candidate_logs.push((
            format!("{TRACE_LOG_PREFIX}{d}{TRACE_LOG_SUFFIX}"),
            MAX_RAW_LOG_TAIL_BYTES,
        ));
        candidate_logs.push((format!("macos-gui-{d}.jsonl"), MAX_RAW_LOG_TAIL_BYTES));
        candidate_logs.push((format!("windows-gui-{d}.jsonl"), MAX_RAW_LOG_TAIL_BYTES));
    }
    candidate_logs.push((PANICS_LOG_NAME.to_string(), MAX_CRASH_TAIL_BYTES));
    candidate_logs.push(("macos-gui-crashes.log".to_string(), MAX_CRASH_TAIL_BYTES));
    candidate_logs.push(("windows-gui-crashes.log".to_string(), MAX_CRASH_TAIL_BYTES));

    for (filename, max_tail) in candidate_logs {
        let full = logs_dir.join(&filename);
        if !full.is_file() {
            continue;
        }
        let Ok(raw_tail) = read_tail_utf8(&full, max_tail) else {
            continue;
        };
        if raw_tail.trim().is_empty() {
            continue;
        }
        let scrubbed = sanitize_multiline_log(&raw_tail);
        let entry_name = format!("logs/{filename}");
        zip.add_file(&entry_name, scrubbed.as_bytes())?;
        included_files.push(json!({ "name": entry_name, "bytes": scrubbed.len() }));
    }

    // 3. Manifest (placed last so it lists every included file & size accurately)
    let manifest = json!({
        "schema": "portico.diag.v3",
        "exported_at": Utc::now(),
        "daemon_version": opts.daemon_version,
        "protocol_version": PROTOCOL_VERSION,
        "os": std::env::consts::OS,
        "arch": std::env::consts::ARCH,
        "pid": std::process::id(),
        "verbose_logging": verbose_logging,
        "user_note": sanitized_note,
        "client_env": opts.client_env,
        "privacy_note": "Sanitized local diagnostic bundle; contains no private keys, passwords, tokens, OTPs, or remote file contents.",
        "files": included_files,
    });
    let manifest_bytes = serde_json::to_vec_pretty(&manifest)?;
    zip.add_file("manifest.json", &manifest_bytes)?;

    let files_included = zip.entries.len();
    let zip_bytes = zip.finish();
    atomic_write_file(&target, &zip_bytes, true)?;

    Ok(DiagExportResult {
        output_path: target.to_string_lossy().to_string(),
        days_included: summary.days.len(),
        log_entries_included: recent_logs.len(),
        recent_errors_included: recent_errors.len(),
        bytes_written: zip_bytes.len() as u64,
        files_included,
        format: Some("zip".into()),
    })
}

fn read_tail_utf8(path: &Path, max_bytes: usize) -> std::io::Result<String> {
    let bytes = fs::read(path)?;
    if bytes.len() <= max_bytes {
        return Ok(String::from_utf8_lossy(&bytes).into_owned());
    }
    let slice = &bytes[bytes.len() - max_bytes..];
    // Advance to the next newline so we don't start mid-UTF8 or mid-JSON line.
    let start = slice
        .iter()
        .position(|&b| b == b'\n')
        .map(|i| i + 1)
        .unwrap_or(0);
    let mut text = String::from("[... truncated older log lines ...]\n");
    text.push_str(&String::from_utf8_lossy(&slice[start..]));
    Ok(text)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn zip_builder_creates_valid_pkzip_with_deflate() {
        let mut z = ZipBuilder::new();
        z.add_file("hello.txt", b"hello portico diagnostic zip!").unwrap();
        z.add_file("logs/sample.log", b"line 1\nline 2\n").unwrap();
        let bytes = z.finish();
        // Verify PKZIP local header magic and EOCD magic
        assert_eq!(&bytes[0..4], b"PK\x03\x04");
        assert!(bytes.windows(4).any(|w| w == b"PK\x05\x06"));
        assert!(bytes.len() > 60);
    }
}
