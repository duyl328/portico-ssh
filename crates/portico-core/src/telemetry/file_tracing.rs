use std::backtrace::Backtrace;
use std::fs::{self, File, OpenOptions};
use std::io::{self, Write};
use std::path::PathBuf;
use std::sync::{Arc, Mutex};

use chrono::{Duration, Local, NaiveDate, Utc};

use crate::telemetry::sanitize::sanitize_detail;

pub const TRACE_LOG_PREFIX: &str = "porticod-trace-";
pub const TRACE_LOG_SUFFIX: &str = ".log";
pub const PANICS_LOG_NAME: &str = "porticod-panics.log";
const MAX_DAILY_TRACE_BYTES: u64 = 30 * 1024 * 1024; // 30 MiB/day
const MAX_PANICS_LOG_BYTES: u64 = 10 * 1024 * 1024; // 10 MiB
const TRACE_RETENTION_DAYS: i64 = 14;

struct FileWriterState {
    date: String,
    file: Option<File>,
    bytes_written: u64,
}

/// Thread-safe daily-rotating file writer for Rust `tracing` output.
///
/// Ensures `porticod` diagnostic logs are ALWAYS persisted under `<data_dir>/logs/porticod-trace-YYYY-MM-DD.log`,
/// even when launched headless with stdout/stderr discarded (Windows `CreateNoWindow` / macOS `nullDevice`).
#[derive(Clone)]
pub struct DailyRotatingFileWriter {
    logs_dir: PathBuf,
    state: Arc<Mutex<FileWriterState>>,
}

impl DailyRotatingFileWriter {
    pub fn new(logs_dir: PathBuf) -> Self {
        let _ = fs::create_dir_all(&logs_dir);
        #[cfg(unix)]
        {
            use std::os::unix::fs::PermissionsExt;
            let _ = fs::set_permissions(&logs_dir, fs::Permissions::from_mode(0o700));
        }
        prune_trace_files(&logs_dir);
        Self {
            logs_dir,
            state: Arc::new(Mutex::new(FileWriterState {
                date: String::new(),
                file: None,
                bytes_written: 0,
            })),
        }
    }

    pub fn logs_dir(&self) -> &PathBuf {
        &self.logs_dir
    }

    fn write_bytes(&self, buf: &[u8]) -> io::Result<usize> {
        let Ok(mut guard) = self.state.lock() else {
            return Ok(buf.len());
        };
        let today = Local::now().format("%Y-%m-%d").to_string();
        if guard.date != today || guard.file.is_none() {
            let _ = fs::create_dir_all(&self.logs_dir);
            let path = self
                .logs_dir
                .join(format!("{TRACE_LOG_PREFIX}{today}{TRACE_LOG_SUFFIX}"));
            let existing_len = fs::metadata(&path).map(|m| m.len()).unwrap_or(0);
            match OpenOptions::new().create(true).append(true).open(&path) {
                Ok(f) => {
                    #[cfg(unix)]
                    {
                        use std::os::unix::fs::PermissionsExt;
                        let _ = fs::set_permissions(&path, fs::Permissions::from_mode(0o600));
                    }
                    guard.date = today;
                    guard.file = Some(f);
                    guard.bytes_written = existing_len;
                    prune_trace_files(&self.logs_dir);
                }
                Err(_) => {
                    return Ok(buf.len());
                }
            }
        }

        if guard.bytes_written >= MAX_DAILY_TRACE_BYTES {
            return Ok(buf.len());
        }

        if let Some(ref mut file) = guard.file {
            let _ = file.write_all(buf);
            guard.bytes_written = guard.bytes_written.saturating_add(buf.len() as u64);
        }
        Ok(buf.len())
    }
}

impl Write for DailyRotatingFileWriter {
    fn write(&mut self, buf: &[u8]) -> io::Result<usize> {
        self.write_bytes(buf)
    }

    fn flush(&mut self) -> io::Result<()> {
        if let Ok(mut guard) = self.state.lock() {
            if let Some(ref mut f) = guard.file {
                let _ = f.flush();
            }
        }
        Ok(())
    }
}

/// Installs a global panic hook that persists sanitized panic payloads and full backtraces
/// into `<logs_dir>/porticod-panics.log` while chaining any previously registered hook.
pub fn install_panic_hook(logs_dir: PathBuf) {
    let _ = fs::create_dir_all(&logs_dir);
    let prev = std::panic::take_hook();
    std::panic::set_hook(Box::new(move |info| {
        let ts = Utc::now().to_rfc3339();
        let thread = std::thread::current();
        let thread_name = thread.name().unwrap_or("<unnamed>");
        let location = info
            .location()
            .map(|l| format!("{}:{}:{}", l.file(), l.line(), l.column()))
            .unwrap_or_else(|| "<unknown>".to_string());
        let raw_payload = if let Some(s) = info.payload().downcast_ref::<&str>() {
            (*s).to_string()
        } else if let Some(s) = info.payload().downcast_ref::<String>() {
            s.clone()
        } else {
            "<non-string panic payload>".to_string()
        };
        let safe_payload = sanitize_detail(&raw_payload);
        let backtrace = Backtrace::force_capture();

        let path = logs_dir.join(PANICS_LOG_NAME);
        if let Ok(meta) = fs::metadata(&path) {
            if meta.len() >= MAX_PANICS_LOG_BYTES {
                let rotated = logs_dir.join("porticod-panics.prev.log");
                let _ = fs::rename(&path, rotated);
            }
        }
        if let Ok(mut f) = OpenOptions::new().create(true).append(true).open(&path) {
            let _ = writeln!(
                f,
                "=== PANIC {ts} pid={} thread={thread_name} location={location} ===\nmessage: {safe_payload}\nbacktrace:\n{backtrace}\n",
                std::process::id()
            );
            let _ = f.flush();
        }
        prev(info);
    }));
}

pub fn prune_trace_files(logs_dir: &PathBuf) {
    let cutoff = Local::now().date_naive() - Duration::days(TRACE_RETENTION_DAYS);
    let Ok(entries) = fs::read_dir(logs_dir) else {
        return;
    };
    for entry in entries.flatten() {
        let name = entry.file_name();
        let Some(name_str) = name.to_str() else {
            continue;
        };
        let Some(date_str) = name_str
            .strip_prefix(TRACE_LOG_PREFIX)
            .and_then(|s| s.strip_suffix(TRACE_LOG_SUFFIX))
        else {
            continue;
        };
        if let Ok(file_date) = NaiveDate::parse_from_str(date_str, "%Y-%m-%d") {
            if file_date < cutoff {
                let _ = fs::remove_file(entry.path());
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use tempfile::tempdir;

    use super::*;

    #[test]
    fn daily_rotating_file_writer_creates_and_appends_trace_log() {
        let dir = tempdir().unwrap();
        let mut writer = DailyRotatingFileWriter::new(dir.path().to_path_buf());
        writer.write_all(b"line one\n").unwrap();
        writer.write_all(b"line two\n").unwrap();
        writer.flush().unwrap();

        let today = Local::now().format("%Y-%m-%d").to_string();
        let expected = dir
            .path()
            .join(format!("{TRACE_LOG_PREFIX}{today}{TRACE_LOG_SUFFIX}"));
        let content = fs::read_to_string(expected).unwrap();
        assert_eq!(content, "line one\nline two\n");
    }
}
