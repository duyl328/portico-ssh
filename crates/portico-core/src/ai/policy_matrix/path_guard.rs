use portico_protocol::Host;

/// Protected system path prefixes that AI writes must never modify regardless of host tier or JIT.
const PROTECTED_SYSTEM_PREFIXES: &[&str] = &[
    "/etc",
    "/private/etc",
    "/boot",
    "/sys",
    "/proc",
    "/dev",
    "/sbin",
    "/bin",
    "/usr/bin",
    "/usr/sbin",
    "/lib",
    "/lib64",
    "/System",
    "/Library/LaunchDaemons",
    "/Library/LaunchAgents",
];

/// Structured reason explaining why a path write was rejected by the host path sandbox.
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum PathViolation {
    /// Target hits a built-in protected system directory, root `/`, or `.ssh` directory.
    ProtectedSystem { path: String },
    /// Target matches an entry in `host.security_policy.deny_paths`.
    ExplicitlyDenied {
        path: String,
        matched_prefix: String,
    },
    /// Target falls outside `host.security_policy.allowed_write_paths`.
    OutsideAllowedPaths { path: String },
}

impl PathViolation {
    pub fn to_message(&self) -> String {
        match self {
            Self::ProtectedSystem { path } => {
                format!("blocked write to protected system path '{path}'")
            }
            Self::ExplicitlyDenied {
                path,
                matched_prefix,
            } => format!(
                "blocked write to denied path '{path}' (matched deny_paths '{matched_prefix}')"
            ),
            Self::OutsideAllowedPaths { path } => {
                format!("blocked write outside allowed_write_paths: '{path}'")
            }
        }
    }
}

/// Normalizes a POSIX-like remote path by collapsing `.` and `..` segments and redundant slashes.
pub fn normalize_posix_path(raw: &str) -> String {
    let trimmed = raw.trim().trim_matches(['\'', '"']);
    if trimmed.is_empty() {
        return String::new();
    }
    let normalized_sep = trimmed.replace('\\', "/");
    let is_abs = normalized_sep.starts_with('/');
    let starts_tilde = normalized_sep == "~" || normalized_sep.starts_with("~/");

    let mut stack: Vec<&str> = Vec::new();
    let rest = if starts_tilde {
        normalized_sep.strip_prefix("~/").unwrap_or("")
    } else {
        normalized_sep.as_str()
    };

    for seg in rest.split('/') {
        match seg {
            "" | "." => {}
            ".." => {
                if !stack.is_empty() && stack.last() != Some(&"..") {
                    stack.pop();
                } else if !is_abs {
                    stack.push("..");
                }
            }
            other => stack.push(other),
        }
    }

    if is_abs {
        if stack.is_empty() {
            "/".into()
        } else {
            format!("/{}", stack.join("/"))
        }
    } else if starts_tilde {
        if stack.is_empty() {
            "~".into()
        } else {
            format!("~/{}", stack.join("/"))
        }
    } else if stack.is_empty() {
        ".".into()
    } else {
        stack.join("/")
    }
}

/// Returns true if `raw_path` refers to root `/`, a protected system directory, or an SSH credential directory.
pub fn is_protected_system_path(raw_path: &str) -> bool {
    let norm = normalize_posix_path(raw_path);
    if norm.is_empty() || norm == "/dev/null" {
        return false;
    }
    if norm == "/" {
        return true;
    }
    // Block any path touching `.ssh` (e.g. `~/.ssh/authorized_keys`, `/root/.ssh/id_ed25519`, `.ssh/config`).
    if norm.split('/').any(|seg| seg == ".ssh") {
        return true;
    }
    // Catch home-escaping traversals like `~/../../etc/passwd`.
    if let Some(after_tilde) = norm.strip_prefix("~/../") {
        let mut stripped = after_tilde;
        while let Some(next) = stripped.strip_prefix("../") {
            stripped = next;
        }
        if stripped.is_empty() || stripped == ".." {
            return true;
        }
        let candidate = format!("/{stripped}");
        if PROTECTED_SYSTEM_PREFIXES
            .iter()
            .any(|prefix| path_matches_prefix(&candidate, prefix))
        {
            return true;
        }
    }
    PROTECTED_SYSTEM_PREFIXES
        .iter()
        .any(|prefix| path_matches_prefix(&norm, prefix))
}

/// Evaluates a candidate write path against built-in system guards and the host's path sandbox.
pub fn inspect_write_path(host: &Host, raw_path: &str) -> Result<(), PathViolation> {
    let norm = normalize_posix_path(raw_path);
    if norm.is_empty() {
        return Ok(());
    }
    if is_protected_system_path(&norm) {
        return Err(PathViolation::ProtectedSystem { path: norm });
    }
    for denied in &host.security_policy.deny_paths {
        let denied_norm = normalize_posix_path(denied);
        if !denied_norm.is_empty() && path_matches_prefix(&norm, &denied_norm) {
            return Err(PathViolation::ExplicitlyDenied {
                path: norm,
                matched_prefix: denied_norm,
            });
        }
    }
    if !host.security_policy.allowed_write_paths.is_empty() {
        let permitted = host
            .security_policy
            .allowed_write_paths
            .iter()
            .any(|allowed| {
                let allowed_norm = normalize_posix_path(allowed);
                !allowed_norm.is_empty() && path_matches_prefix(&norm, &allowed_norm)
            });
        if !permitted {
            return Err(PathViolation::OutsideAllowedPaths { path: norm });
        }
    }
    Ok(())
}

/// Validates whether a write to `raw_path` is permitted by built-in system guards and host path policy.
pub fn check_write_path(host: &Host, raw_path: &str) -> Result<(), String> {
    inspect_write_path(host, raw_path).map_err(|v| v.to_message())
}

pub(super) fn path_matches_prefix(normalized_path: &str, normalized_prefix: &str) -> bool {
    if normalized_prefix == "/" {
        return normalized_path.starts_with('/');
    }
    let clean_prefix = normalized_prefix.trim_end_matches('/');
    normalized_path == clean_prefix
        || normalized_path
            .strip_prefix(clean_prefix)
            .is_some_and(|rest| rest.starts_with('/'))
}
