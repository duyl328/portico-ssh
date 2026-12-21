use std::path::{Path, PathBuf};

use directories::ProjectDirs;

use crate::{CoreError, CoreResult};

#[derive(Debug, Clone)]
pub struct AppPaths {
    data_dir: PathBuf,
    ipc_override: Option<String>,
}

impl AppPaths {
    pub fn resolve(data_dir_override: Option<PathBuf>, ipc_override: Option<String>) -> CoreResult<Self> {
        let data_dir = if let Some(dir) = data_dir_override {
            dir
        } else if let Ok(env_dir) = std::env::var("PORTICO_DATA_DIR") {
            PathBuf::from(env_dir)
        } else {
            let proj = ProjectDirs::from("io", "portico", "portico").ok_or_else(|| {
                CoreError::InvalidInput("cannot resolve platform data directory".into())
            })?;
            proj.data_local_dir().to_path_buf()
        };

        Ok(Self {
            data_dir,
            ipc_override,
        })
    }

    pub fn from_data_dir(data_dir: impl Into<PathBuf>) -> Self {
        Self {
            data_dir: data_dir.into(),
            ipc_override: None,
        }
    }

    pub fn with_ipc_override(mut self, endpoint: impl Into<String>) -> Self {
        self.ipc_override = Some(endpoint.into());
        self
    }

    pub fn data_dir(&self) -> &Path {
        &self.data_dir
    }

    pub fn hosts_file(&self) -> PathBuf {
        self.data_dir.join("hosts.json")
    }

    pub fn commands_file(&self) -> PathBuf {
        self.data_dir.join("commands.json")
    }

    pub fn tunnels_file(&self) -> PathBuf {
        self.data_dir.join("tunnels.json")
    }

    pub fn vault_file(&self) -> PathBuf {
        self.data_dir.join("vault.portico.json")
    }

    pub fn network_config_file(&self) -> PathBuf {
        self.data_dir.join("network.json")
    }

    pub fn ai_config_file(&self) -> PathBuf {
        self.data_dir.join("ai_policy.json")
    }

    pub fn ai_activity_file(&self) -> PathBuf {
        self.data_dir.join("ai_activity.json")
    }

    pub fn stats_dir(&self) -> PathBuf {
        self.data_dir.join("stats")
    }

    pub fn logs_dir(&self) -> PathBuf {
        self.data_dir.join("logs")
    }

    pub fn ensure_dirs(&self) -> CoreResult<()> {
        std::fs::create_dir_all(&self.data_dir)?;
        #[cfg(unix)]
        {
            use std::os::unix::fs::PermissionsExt;
            let _ = std::fs::set_permissions(&self.data_dir, std::fs::Permissions::from_mode(0o700));
        }
        Ok(())
    }

    /// Returns the local IPC endpoint path:
    /// - Unix: domain socket path (guarding against macOS 104-byte sun_path limit)
    /// - Windows: named pipe path (`\\.\pipe\portico-...`)
    pub fn ipc_endpoint(&self) -> String {
        if let Some(ref custom) = self.ipc_override {
            return custom.clone();
        }

        #[cfg(windows)]
        {
            let hash = stable_path_hash(&self.data_dir);
            format!(r"\\.\pipe\portico-daemon-{hash:016x}")
        }

        #[cfg(not(windows))]
        {
            let direct = self.data_dir.join("porticod.sock");
            let direct_str = direct.to_string_lossy().to_string();
            // macOS sockaddr_un.sun_path is limited to 104 bytes.
            if direct_str.len() <= 96 {
                direct_str
            } else {
                let hash = stable_path_hash(&self.data_dir);
                let user = std::env::var("USER")
                    .unwrap_or_else(|_| std::process::id().to_string());
                let user_tag: String = user
                    .chars()
                    .filter(|c| c.is_ascii_alphanumeric())
                    .take(12)
                    .collect();
                PathBuf::from("/tmp")
                    .join(format!("portico-{user_tag}"))
                    .join(format!("d-{hash:012x}.sock"))
                    .to_string_lossy()
                    .to_string()
            }
        }
    }
}

/// Deterministic 64-bit FNV-1a hash over UTF-8 bytes so Rust (`porticod`/`portico`) and
/// native desktop clients (e.g. Windows WPF C#) derive identical IPC pipe names.
pub fn stable_path_hash(path: &Path) -> u64 {
    const FNV_OFFSET: u64 = 0xcbf2_9ce4_8422_2325;
    const FNV_PRIME: u64 = 0x0000_0100_0000_01b3;
    let mut hash = FNV_OFFSET;
    for &b in path.to_string_lossy().as_bytes() {
        hash ^= u64::from(b);
        hash = hash.wrapping_mul(FNV_PRIME);
    }
    hash
}

pub fn atomic_write_file(path: &Path, bytes: &[u8], restrictive_permissions: bool) -> CoreResult<()> {
    if let Some(parent) = path.parent() {
        std::fs::create_dir_all(parent)?;
    }
    let tmp_path = path.with_extension(format!("tmp-{}", uuid::Uuid::new_v4()));
    std::fs::write(&tmp_path, bytes)?;
    #[cfg(unix)]
    if restrictive_permissions {
        use std::os::unix::fs::PermissionsExt;
        std::fs::set_permissions(&tmp_path, std::fs::Permissions::from_mode(0o600))?;
    }
    #[cfg(not(unix))]
    let _ = restrictive_permissions;

    #[cfg(windows)]
    {
        let mut last_err = None;
        for _ in 0..5 {
            match std::fs::rename(&tmp_path, path) {
                Ok(()) => return Ok(()),
                Err(err) if err.kind() == std::io::ErrorKind::PermissionDenied => {
                    last_err = Some(err);
                    std::thread::sleep(std::time::Duration::from_millis(20));
                }
                Err(err) => {
                    let _ = std::fs::remove_file(&tmp_path);
                    return Err(err.into());
                }
            }
        }
        let _ = std::fs::remove_file(&tmp_path);
        return Err(last_err.unwrap().into());
    }
    #[cfg(not(windows))]
    {
        std::fs::rename(&tmp_path, path)?;
        Ok(())
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn stable_path_hash_matches_cross_language_fnv1a64() {
        // Matches C# FNV-1a 64-bit over UTF-8 bytes of the exact path string.
        let p = Path::new(r"C:\Users\alice\AppData\Local\portico\portico\data");
        assert_eq!(stable_path_hash(p), 0xb4cb_36e7_764c_8cd0_u64);
    }
}
