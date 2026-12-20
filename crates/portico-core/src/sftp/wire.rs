use chrono::{DateTime, Utc};

use crate::{CoreError, CoreResult};

// Standard OpenSSH SFTP v3 packet types
pub const SSH_FXP_INIT: u8 = 1;
pub const SSH_FXP_VERSION: u8 = 2;
pub const SSH_FXP_OPEN: u8 = 3;
pub const SSH_FXP_CLOSE: u8 = 4;
pub const SSH_FXP_READ: u8 = 5;
pub const SSH_FXP_WRITE: u8 = 6;
pub const SSH_FXP_LSTAT: u8 = 7;
pub const SSH_FXP_FSTAT: u8 = 8;
pub const SSH_FXP_SETSTAT: u8 = 9;
pub const SSH_FXP_OPENDIR: u8 = 11;
pub const SSH_FXP_READDIR: u8 = 12;
pub const SSH_FXP_REMOVE: u8 = 13;
pub const SSH_FXP_MKDIR: u8 = 14;
pub const SSH_FXP_RMDIR: u8 = 15;
pub const SSH_FXP_REALPATH: u8 = 16;
pub const SSH_FXP_STAT: u8 = 17;
pub const SSH_FXP_RENAME: u8 = 18;
pub const SSH_FXP_READLINK: u8 = 19;
pub const SSH_FXP_SYMLINK: u8 = 20;
pub const SSH_FXP_STATUS: u8 = 101;
pub const SSH_FXP_HANDLE: u8 = 102;
pub const SSH_FXP_DATA: u8 = 103;
pub const SSH_FXP_NAME: u8 = 104;
pub const SSH_FXP_ATTRS: u8 = 105;

// Open flags
pub const SSH_FXF_READ: u32 = 0x0000_0001;
pub const SSH_FXF_WRITE: u32 = 0x0000_0002;
pub const SSH_FXF_CREAT: u32 = 0x0000_0008;
pub const SSH_FXF_TRUNC: u32 = 0x0000_0010;

// Attr flags
pub const SSH_FILEXFER_ATTR_SIZE: u32 = 0x0000_0001;
pub const SSH_FILEXFER_ATTR_UIDGID: u32 = 0x0000_0002;
pub const SSH_FILEXFER_ATTR_PERMISSIONS: u32 = 0x0000_0004;
pub const SSH_FILEXFER_ATTR_ACMODTIME: u32 = 0x0000_0008;
pub const SSH_FILEXFER_ATTR_EXTENDED: u32 = 0x8000_0000;

// Status codes
pub const SSH_FX_OK: u32 = 0;
pub const SSH_FX_EOF: u32 = 1;
pub const SSH_FX_NO_SUCH_FILE: u32 = 2;
pub const SSH_FX_PERMISSION_DENIED: u32 = 3;

#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub struct SftpAttrs {
    pub size: Option<u64>,
    pub uid: Option<u32>,
    pub gid: Option<u32>,
    pub permissions: Option<u32>,
    pub atime: Option<u32>,
    pub mtime: Option<u32>,
}

impl SftpAttrs {
    pub fn is_dir(&self) -> bool {
        self.permissions
            .map(|p| (p & 0o170000) == 0o040000)
            .unwrap_or(false)
    }

    pub fn is_symlink(&self) -> bool {
        self.permissions
            .map(|p| (p & 0o170000) == 0o120000)
            .unwrap_or(false)
    }

    pub fn modified_datetime(&self) -> Option<DateTime<Utc>> {
        self.mtime
            .and_then(|secs| DateTime::from_timestamp(secs as i64, 0))
    }

    pub fn permissions_string(&self) -> String {
        format_mode_permissions(self.permissions.unwrap_or(0o100644))
    }
}

#[derive(Debug, Clone)]
pub struct SftpNameItem {
    pub filename: String,
    pub longname: String,
    pub attrs: SftpAttrs,
}

pub struct WireWriter {
    buf: Vec<u8>,
}

impl WireWriter {
    pub fn new(packet_type: u8) -> Self {
        let mut buf = Vec::with_capacity(128);
        buf.extend_from_slice(&[0u8; 4]); // placeholder for length
        buf.push(packet_type);
        Self { buf }
    }

    pub fn put_u32(&mut self, v: u32) {
        self.buf.extend_from_slice(&v.to_be_bytes());
    }

    pub fn put_u64(&mut self, v: u64) {
        self.buf.extend_from_slice(&v.to_be_bytes());
    }

    pub fn put_bytes(&mut self, data: &[u8]) {
        self.put_u32(data.len() as u32);
        self.buf.extend_from_slice(data);
    }

    pub fn put_str(&mut self, s: &str) {
        self.put_bytes(s.as_bytes());
    }

    pub fn put_empty_attrs(&mut self) {
        self.put_u32(0);
    }

    pub fn put_permissions_attrs(&mut self, mode: u32) {
        self.put_u32(SSH_FILEXFER_ATTR_PERMISSIONS);
        self.put_u32(mode);
    }

    pub fn finish(mut self) -> Vec<u8> {
        let payload_len = (self.buf.len() - 4) as u32;
        self.buf[0..4].copy_from_slice(&payload_len.to_be_bytes());
        self.buf
    }
}

pub struct WireReader<'a> {
    data: &'a [u8],
    pos: usize,
}

impl<'a> WireReader<'a> {
    pub fn new(data: &'a [u8]) -> Self {
        Self { data, pos: 0 }
    }

    pub fn get_u8(&mut self) -> CoreResult<u8> {
        if self.pos + 1 > self.data.len() {
            return Err(CoreError::Ssh("unexpected EOF reading SFTP u8".into()));
        }
        let b = self.data[self.pos];
        self.pos += 1;
        Ok(b)
    }

    pub fn get_u32(&mut self) -> CoreResult<u32> {
        if self.pos + 4 > self.data.len() {
            return Err(CoreError::Ssh("unexpected EOF reading SFTP u32".into()));
        }
        let v = u32::from_be_bytes([
            self.data[self.pos],
            self.data[self.pos + 1],
            self.data[self.pos + 2],
            self.data[self.pos + 3],
        ]);
        self.pos += 4;
        Ok(v)
    }

    pub fn get_u64(&mut self) -> CoreResult<u64> {
        if self.pos + 8 > self.data.len() {
            return Err(CoreError::Ssh("unexpected EOF reading SFTP u64".into()));
        }
        let mut arr = [0u8; 8];
        arr.copy_from_slice(&self.data[self.pos..self.pos + 8]);
        self.pos += 8;
        Ok(u64::from_be_bytes(arr))
    }

    pub fn get_bytes(&mut self) -> CoreResult<Vec<u8>> {
        let len = self.get_u32()? as usize;
        if self.pos + len > self.data.len() {
            return Err(CoreError::Ssh("unexpected EOF reading SFTP bytes".into()));
        }
        let out = self.data[self.pos..self.pos + len].to_vec();
        self.pos += len;
        Ok(out)
    }

    pub fn get_str(&mut self) -> CoreResult<String> {
        let bytes = self.get_bytes()?;
        Ok(String::from_utf8_lossy(&bytes).into_owned())
    }

    pub fn get_attrs(&mut self) -> CoreResult<SftpAttrs> {
        let flags = self.get_u32()?;
        let mut attrs = SftpAttrs::default();
        if (flags & SSH_FILEXFER_ATTR_SIZE) != 0 {
            attrs.size = Some(self.get_u64()?);
        }
        if (flags & SSH_FILEXFER_ATTR_UIDGID) != 0 {
            attrs.uid = Some(self.get_u32()?);
            attrs.gid = Some(self.get_u32()?);
        }
        if (flags & SSH_FILEXFER_ATTR_PERMISSIONS) != 0 {
            attrs.permissions = Some(self.get_u32()?);
        }
        if (flags & SSH_FILEXFER_ATTR_ACMODTIME) != 0 {
            attrs.atime = Some(self.get_u32()?);
            attrs.mtime = Some(self.get_u32()?);
        }
        if (flags & SSH_FILEXFER_ATTR_EXTENDED) != 0 {
            let count = self.get_u32()?;
            for _ in 0..count {
                let _ = self.get_bytes()?;
                let _ = self.get_bytes()?;
            }
        }
        Ok(attrs)
    }
}

pub fn format_mode_permissions(mode: u32) -> String {
    let kind = match mode & 0o170000 {
        0o040000 => 'd',
        0o120000 => 'l',
        0o060000 => 'b',
        0o020000 => 'c',
        0o010000 => 'p',
        0o140000 => 's',
        _ => '-',
    };
    let mut s = String::with_capacity(10);
    s.push(kind);
    let bits = [
        (0o400, 'r'),
        (0o200, 'w'),
        (0o100, 'x'),
        (0o040, 'r'),
        (0o020, 'w'),
        (0o010, 'x'),
        (0o004, 'r'),
        (0o002, 'w'),
        (0o001, 'x'),
    ];
    for (mask, ch) in bits {
        s.push(if (mode & mask) != 0 { ch } else { '-' });
    }
    s
}

/// Parses owner & group names from SFTP `longname` (e.g. `drwxr-xr-x 2 unitree staff 4096 Dec 20 ...`).
pub fn parse_owner_group_from_longname(longname: &str, uid: Option<u32>, gid: Option<u32>) -> (String, String) {
    let parts: Vec<&str> = longname.split_whitespace().collect();
    if parts.len() >= 4 {
        return (parts[2].to_string(), parts[3].to_string());
    }
    let owner = uid.map(|u| u.to_string()).unwrap_or_else(|| "-".into());
    let group = gid.map(|g| g.to_string()).unwrap_or_else(|| "-".into());
    (owner, group)
}

/// Strict POSIX single-quote shell escaping (safe for arbitrary filenames with spaces/quotes/$).
pub fn shell_escape(input: &str) -> String {
    if input.is_empty() {
        return "''".into();
    }
    let mut out = String::with_capacity(input.len() + 2);
    out.push('\'');
    for ch in input.chars() {
        if ch == '\'' {
            out.push_str("'\"'\"'");
        } else {
            out.push(ch);
        }
    }
    out.push('\'');
    out
}

pub fn normalize_remote_path(raw: &str) -> String {
    let trimmed = raw.trim();
    if trimmed.is_empty() {
        return "/".into();
    }
    let mut parts: Vec<&str> = Vec::new();
    for seg in trimmed.split('/') {
        if seg.is_empty() || seg == "." {
            continue;
        }
        if seg == ".." {
            parts.pop();
        } else {
            parts.push(seg);
        }
    }
    if parts.is_empty() {
        "/".into()
    } else {
        format!("/{}", parts.join("/"))
    }
}

pub fn join_remote_path(dir: &str, name: &str) -> String {
    let base = normalize_remote_path(dir);
    let clean_name = name.trim_start_matches('/');
    if base == "/" {
        format!("/{clean_name}")
    } else {
        format!("{base}/{clean_name}")
    }
}

pub fn parent_remote_path(path: &str) -> String {
    let norm = normalize_remote_path(path);
    if norm == "/" {
        return "/".into();
    }
    match norm.rsplit_once('/') {
        Some(("", _)) => "/".into(),
        Some((parent, _)) => parent.to_string(),
        None => "/".into(),
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn wire_roundtrip_and_permissions() {
        let mut w = WireWriter::new(SSH_FXP_STAT);
        w.put_u32(42);
        w.put_str("/opt/dog_ws");
        let packet = w.finish();
        let len = u32::from_be_bytes([packet[0], packet[1], packet[2], packet[3]]) as usize;
        assert_eq!(len, packet.len() - 4);

        let mut r = WireReader::new(&packet[4..]);
        assert_eq!(r.get_u8().unwrap(), SSH_FXP_STAT);
        assert_eq!(r.get_u32().unwrap(), 42);
        assert_eq!(r.get_str().unwrap(), "/opt/dog_ws");

        assert_eq!(format_mode_permissions(0o040755), "drwxr-xr-x");
        assert_eq!(format_mode_permissions(0o100644), "-rw-r--r--");
        assert_eq!(format_mode_permissions(0o120777), "lrwxrwxrwx");
    }

    #[test]
    fn shell_escape_handles_quotes_and_injection() {
        assert_eq!(shell_escape("simple.txt"), "'simple.txt'");
        assert_eq!(shell_escape("a'b; rm -rf /"), "'a'\"'\"'b; rm -rf /'");
    }

    #[test]
    fn path_helpers_work() {
        assert_eq!(normalize_remote_path("/opt//dog_ws/./config/../logs/"), "/opt/dog_ws/logs");
        assert_eq!(join_remote_path("/", "etc"), "/etc");
        assert_eq!(join_remote_path("/opt/dog_ws", "config"), "/opt/dog_ws/config");
        assert_eq!(parent_remote_path("/opt/dog_ws/config"), "/opt/dog_ws");
        assert_eq!(parent_remote_path("/etc"), "/");
    }
}
