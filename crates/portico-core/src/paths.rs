use std::collections::hash_map::DefaultHasher;
use std::hash::{Hash, Hasher};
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

fn stable_path_hash(path: &Path) -> u64 {
    let mut hasher = DefaultHasher::new();
    path.to_string_lossy().hash(&mut hasher);
    hasher.finish()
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
    std::fs::rename(&tmp_path, path)?;
    Ok(())
}
