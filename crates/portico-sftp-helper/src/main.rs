//! Ultra-lightweight, zero-dependency SFTP v3 server over stdin/stdout.
//! Designed for static musl compilation (~300-450 KB) and non-invasive deployment to
//! `~/.portico/bin/portico-sftp-server` on OpenWrt/Dropbear, Alpine, and embedded Linux hosts.

use std::collections::HashMap;
use std::env;
use std::fs::{self, File, Metadata, OpenOptions};
use std::io::{self, BufReader, BufWriter, Read, Seek, SeekFrom, Write};
#[cfg(unix)]
use std::os::unix::fs::{MetadataExt, PermissionsExt, symlink as unix_symlink};
use std::path::{Component, Path, PathBuf};
#[cfg(not(unix))]
use std::time::UNIX_EPOCH;

// SFTP v3 packet types
const SSH_FXP_INIT: u8 = 1;
const SSH_FXP_VERSION: u8 = 2;
const SSH_FXP_OPEN: u8 = 3;
const SSH_FXP_CLOSE: u8 = 4;
const SSH_FXP_READ: u8 = 5;
const SSH_FXP_WRITE: u8 = 6;
const SSH_FXP_LSTAT: u8 = 7;
const SSH_FXP_FSTAT: u8 = 8;
const SSH_FXP_SETSTAT: u8 = 9;
const SSH_FXP_OPENDIR: u8 = 11;
const SSH_FXP_READDIR: u8 = 12;
const SSH_FXP_REMOVE: u8 = 13;
const SSH_FXP_MKDIR: u8 = 14;
const SSH_FXP_RMDIR: u8 = 15;
const SSH_FXP_REALPATH: u8 = 16;
const SSH_FXP_STAT: u8 = 17;
const SSH_FXP_RENAME: u8 = 18;
const SSH_FXP_READLINK: u8 = 19;
const SSH_FXP_SYMLINK: u8 = 20;

const SSH_FXP_STATUS: u8 = 101;
const SSH_FXP_HANDLE: u8 = 102;
const SSH_FXP_DATA: u8 = 103;
const SSH_FXP_NAME: u8 = 104;
const SSH_FXP_ATTRS: u8 = 105;

// Status codes
const SSH_FX_OK: u32 = 0;
const SSH_FX_EOF: u32 = 1;
const SSH_FX_NO_SUCH_FILE: u32 = 2;
const SSH_FX_PERMISSION_DENIED: u32 = 3;
const SSH_FX_FAILURE: u32 = 4;
const SSH_FX_BAD_MESSAGE: u32 = 5;
const SSH_FX_OP_UNSUPPORTED: u32 = 8;

// Open flags
const SSH_FXF_READ: u32 = 0x0000_0001;
const SSH_FXF_WRITE: u32 = 0x0000_0002;
const SSH_FXF_APPEND: u32 = 0x0000_0004;
const SSH_FXF_CREAT: u32 = 0x0000_0008;
const SSH_FXF_TRUNC: u32 = 0x0000_0010;
const SSH_FXF_EXCL: u32 = 0x0000_0020;

// Attr flags
const SSH_FILEXFER_ATTR_SIZE: u32 = 0x0000_0001;
const SSH_FILEXFER_ATTR_UIDGID: u32 = 0x0000_0002;
const SSH_FILEXFER_ATTR_PERMISSIONS: u32 = 0x0000_0004;
const SSH_FILEXFER_ATTR_ACMODTIME: u32 = 0x0000_0008;

const MAX_PACKET_SIZE: usize = 4 * 1024 * 1024;
const READDIR_BATCH_SIZE: usize = 128;

enum Handle {
    File(File),
    Dir {
        entries: Vec<(String, Metadata)>,
        cursor: usize,
    },
}

struct ServerState {
    next_handle: u64,
    handles: HashMap<Vec<u8>, Handle>,
    read_buf: Vec<u8>,
}

impl ServerState {
    fn new() -> Self {
        Self {
            next_handle: 1,
            handles: HashMap::new(),
            read_buf: vec![0u8; 256 * 1024],
        }
    }

    fn alloc_handle(&mut self, handle: Handle) -> Vec<u8> {
        let id = self.next_handle;
        self.next_handle += 1;
        let key = id.to_be_bytes().to_vec();
        self.handles.insert(key.clone(), handle);
        key
    }
}

struct Reader<'a> {
    buf: &'a [u8],
    pos: usize,
}

impl<'a> Reader<'a> {
    fn new(buf: &'a [u8]) -> Self {
        Self { buf, pos: 0 }
    }

    fn get_u8(&mut self) -> Result<u8, ()> {
        if self.pos >= self.buf.len() {
            return Err(());
        }
        let b = self.buf[self.pos];
        self.pos += 1;
        Ok(b)
    }

    fn get_u32(&mut self) -> Result<u32, ()> {
        if self.pos + 4 > self.buf.len() {
            return Err(());
        }
        let v = u32::from_be_bytes([
            self.buf[self.pos],
            self.buf[self.pos + 1],
            self.buf[self.pos + 2],
            self.buf[self.pos + 3],
        ]);
        self.pos += 4;
        Ok(v)
    }

    fn get_u64(&mut self) -> Result<u64, ()> {
        if self.pos + 8 > self.buf.len() {
            return Err(());
        }
        let v = u64::from_be_bytes([
            self.buf[self.pos],
            self.buf[self.pos + 1],
            self.buf[self.pos + 2],
            self.buf[self.pos + 3],
            self.buf[self.pos + 4],
            self.buf[self.pos + 5],
            self.buf[self.pos + 6],
            self.buf[self.pos + 7],
        ]);
        self.pos += 8;
        Ok(v)
    }

    fn get_bytes(&mut self) -> Result<&'a [u8], ()> {
        let len = self.get_u32()? as usize;
        if self.pos + len > self.buf.len() {
            return Err(());
        }
        let slice = &self.buf[self.pos..self.pos + len];
        self.pos += len;
        Ok(slice)
    }

    fn get_str(&mut self) -> Result<String, ()> {
        let b = self.get_bytes()?;
        Ok(String::from_utf8_lossy(b).into_owned())
    }

    /// Parses optional SFTP v3 attrs, returning `permissions` if set.
    fn get_attrs_permissions(&mut self) -> Result<Option<u32>, ()> {
        let flags = self.get_u32()?;
        if flags & SSH_FILEXFER_ATTR_SIZE != 0 {
            let _ = self.get_u64()?;
        }
        if flags & SSH_FILEXFER_ATTR_UIDGID != 0 {
            let _ = self.get_u32()?;
            let _ = self.get_u32()?;
        }
        let perms = if flags & SSH_FILEXFER_ATTR_PERMISSIONS != 0 {
            Some(self.get_u32()?)
        } else {
            None
        };
        if flags & SSH_FILEXFER_ATTR_ACMODTIME != 0 {
            let _ = self.get_u32()?;
            let _ = self.get_u32()?;
        }
        Ok(perms)
    }
}

struct Writer {
    buf: Vec<u8>,
}

impl Writer {
    fn new(ptype: u8) -> Self {
        let mut buf = Vec::with_capacity(64);
        buf.extend_from_slice(&[0u8; 4]); // placeholder for packet length
        buf.push(ptype);
        Self { buf }
    }

    fn put_u32(&mut self, v: u32) {
        self.buf.extend_from_slice(&v.to_be_bytes());
    }

    fn put_u64(&mut self, v: u64) {
        self.buf.extend_from_slice(&v.to_be_bytes());
    }

    fn put_bytes(&mut self, b: &[u8]) {
        self.put_u32(b.len() as u32);
        self.buf.extend_from_slice(b);
    }

    fn put_str(&mut self, s: &str) {
        self.put_bytes(s.as_bytes());
    }

    fn put_metadata(&mut self, meta: &Metadata) {
        let flags = SSH_FILEXFER_ATTR_SIZE
            | SSH_FILEXFER_ATTR_UIDGID
            | SSH_FILEXFER_ATTR_PERMISSIONS
            | SSH_FILEXFER_ATTR_ACMODTIME;
        self.put_u32(flags);
        self.put_u64(meta_size(meta));
        self.put_u32(meta_uid(meta));
        self.put_u32(meta_gid(meta));
        self.put_u32(meta_mode(meta));
        self.put_u32(meta_atime(meta));
        self.put_u32(meta_mtime(meta));
    }

    fn finish(mut self) -> Vec<u8> {
        let payload_len = (self.buf.len() - 4) as u32;
        self.buf[..4].copy_from_slice(&payload_len.to_be_bytes());
        self.buf
    }
}

fn status_packet(id: u32, code: u32, msg: &str) -> Vec<u8> {
    let mut w = Writer::new(SSH_FXP_STATUS);
    w.put_u32(id);
    w.put_u32(code);
    w.put_str(msg);
    w.put_str("en");
    w.finish()
}

fn io_err_to_status(id: u32, err: io::Error) -> Vec<u8> {
    let code = match err.kind() {
        io::ErrorKind::NotFound => SSH_FX_NO_SUCH_FILE,
        io::ErrorKind::PermissionDenied => SSH_FX_PERMISSION_DENIED,
        _ => SSH_FX_FAILURE,
    };
    status_packet(id, code, &err.to_string())
}

fn format_mode(mode: u32) -> String {
    let ftype = match mode & 0o170000 {
        0o040000 => 'd',
        0o120000 => 'l',
        0o020000 => 'c',
        0o060000 => 'b',
        0o010000 => 'p',
        0o140000 => 's',
        _ => '-',
    };
    let mut s = String::with_capacity(10);
    s.push(ftype);
    for shift in [6, 3, 0] {
        let bits = (mode >> shift) & 7;
        s.push(if bits & 4 != 0 { 'r' } else { '-' });
        s.push(if bits & 2 != 0 { 'w' } else { '-' });
        s.push(if bits & 1 != 0 { 'x' } else { '-' });
    }
    s
}

fn meta_size(meta: &Metadata) -> u64 {
    #[cfg(unix)]
    {
        meta.size()
    }
    #[cfg(not(unix))]
    {
        meta.len()
    }
}

fn meta_uid(meta: &Metadata) -> u32 {
    #[cfg(unix)]
    {
        meta.uid()
    }
    #[cfg(not(unix))]
    {
        let _ = meta;
        0
    }
}

fn meta_gid(meta: &Metadata) -> u32 {
    #[cfg(unix)]
    {
        meta.gid()
    }
    #[cfg(not(unix))]
    {
        let _ = meta;
        0
    }
}

fn meta_mode(meta: &Metadata) -> u32 {
    #[cfg(unix)]
    {
        meta.mode()
    }
    #[cfg(not(unix))]
    {
        if meta.is_dir() {
            0o040755
        } else if meta.permissions().readonly() {
            0o100444
        } else {
            0o100644
        }
    }
}

fn meta_nlink(meta: &Metadata) -> u64 {
    #[cfg(unix)]
    {
        meta.nlink()
    }
    #[cfg(not(unix))]
    {
        let _ = meta;
        1
    }
}

fn meta_atime(meta: &Metadata) -> u32 {
    #[cfg(unix)]
    {
        meta.atime().max(0) as u32
    }
    #[cfg(not(unix))]
    {
        meta.accessed()
            .ok()
            .and_then(|t| t.duration_since(UNIX_EPOCH).ok())
            .map(|d| d.as_secs().min(u32::MAX as u64) as u32)
            .unwrap_or(0)
    }
}

fn meta_mtime(meta: &Metadata) -> u32 {
    #[cfg(unix)]
    {
        meta.mtime().max(0) as u32
    }
    #[cfg(not(unix))]
    {
        meta.modified()
            .ok()
            .and_then(|t| t.duration_since(UNIX_EPOCH).ok())
            .map(|d| d.as_secs().min(u32::MAX as u64) as u32)
            .unwrap_or(0)
    }
}

fn apply_mode(path: &Path, mode: u32) -> io::Result<()> {
    #[cfg(unix)]
    {
        fs::set_permissions(path, fs::Permissions::from_mode(mode & 0o7777))
    }
    #[cfg(not(unix))]
    {
        let mut perms = fs::metadata(path)?.permissions();
        perms.set_readonly((mode & 0o222) == 0);
        fs::set_permissions(path, perms)
    }
}

fn create_symlink(target: &Path, link: PathBuf) -> io::Result<()> {
    #[cfg(unix)]
    {
        unix_symlink(target, link)
    }
    #[cfg(not(unix))]
    {
        let _ = (target, link);
        Err(io::Error::new(
            io::ErrorKind::Unsupported,
            "symlinks are not supported on this platform",
        ))
    }
}

fn format_longname(name: &str, meta: &Metadata) -> String {
    format!(
        "{} {:>3} {:<8} {:<8} {:>8} Jan  1 00:00 {}",
        format_mode(meta_mode(meta)),
        meta_nlink(meta),
        meta_uid(meta),
        meta_gid(meta),
        meta_size(meta),
        name
    )
}

fn resolve_path(raw: &str) -> PathBuf {
    let trimmed = raw.trim();
    if trimmed.is_empty() || trimmed == "." {
        return env::current_dir().unwrap_or_else(|_| PathBuf::from("/"));
    }
    let p = Path::new(trimmed);
    if p.is_absolute() {
        p.to_path_buf()
    } else {
        env::current_dir()
            .unwrap_or_else(|_| PathBuf::from("/"))
            .join(p)
    }
}

fn lexical_normalize(path: &Path) -> PathBuf {
    let mut out = PathBuf::new();
    for comp in path.components() {
        match comp {
            Component::Prefix(p) => out.push(p.as_os_str()),
            Component::RootDir => out.push("/"),
            Component::CurDir => {}
            Component::ParentDir => {
                out.pop();
            }
            Component::Normal(c) => out.push(c),
        }
    }
    if out.as_os_str().is_empty() {
        PathBuf::from("/")
    } else {
        out
    }
}

fn handle_packet(state: &mut ServerState, payload: &[u8]) -> Vec<u8> {
    let mut r = Reader::new(payload);
    let Ok(ptype) = r.get_u8() else {
        return status_packet(0, SSH_FX_BAD_MESSAGE, "empty packet");
    };

    if ptype == SSH_FXP_INIT {
        let _client_ver = r.get_u32().unwrap_or(3);
        let mut w = Writer::new(SSH_FXP_VERSION);
        w.put_u32(3);
        return w.finish();
    }

    let Ok(id) = r.get_u32() else {
        return status_packet(0, SSH_FX_BAD_MESSAGE, "missing request id");
    };

    match ptype {
        SSH_FXP_REALPATH => {
            let Ok(raw) = r.get_str() else {
                return status_packet(id, SSH_FX_BAD_MESSAGE, "bad realpath");
            };
            let target = resolve_path(&raw);
            let resolved = fs::canonicalize(&target).unwrap_or_else(|_| lexical_normalize(&target));
            let s = resolved.to_string_lossy();
            let mut w = Writer::new(SSH_FXP_NAME);
            w.put_u32(id);
            w.put_u32(1);
            w.put_str(&s);
            w.put_str(&s);
            w.put_u32(0); // empty attrs
            w.finish()
        }

        SSH_FXP_STAT | SSH_FXP_LSTAT => {
            let Ok(raw) = r.get_str() else {
                return status_packet(id, SSH_FX_BAD_MESSAGE, "bad stat path");
            };
            let target = resolve_path(&raw);
            let res = if ptype == SSH_FXP_STAT {
                fs::metadata(&target)
            } else {
                fs::symlink_metadata(&target)
            };
            match res {
                Ok(meta) => {
                    let mut w = Writer::new(SSH_FXP_ATTRS);
                    w.put_u32(id);
                    w.put_metadata(&meta);
                    w.finish()
                }
                Err(e) => io_err_to_status(id, e),
            }
        }

        SSH_FXP_FSTAT => {
            let Ok(hkey) = r.get_bytes() else {
                return status_packet(id, SSH_FX_BAD_MESSAGE, "bad handle");
            };
            match state.handles.get(hkey) {
                Some(Handle::File(f)) => match f.metadata() {
                    Ok(meta) => {
                        let mut w = Writer::new(SSH_FXP_ATTRS);
                        w.put_u32(id);
                        w.put_metadata(&meta);
                        w.finish()
                    }
                    Err(e) => io_err_to_status(id, e),
                },
                _ => status_packet(id, SSH_FX_FAILURE, "invalid file handle"),
            }
        }

        SSH_FXP_OPENDIR => {
            let Ok(raw) = r.get_str() else {
                return status_packet(id, SSH_FX_BAD_MESSAGE, "bad opendir path");
            };
            let target = resolve_path(&raw);
            match fs::read_dir(&target) {
                Ok(rd) => {
                    let mut entries = Vec::new();
                    for item in rd.flatten() {
                        let name = item.file_name().to_string_lossy().into_owned();
                        if let Ok(meta) = fs::symlink_metadata(item.path()) {
                            entries.push((name, meta));
                        }
                    }
                    let hkey = state.alloc_handle(Handle::Dir { entries, cursor: 0 });
                    let mut w = Writer::new(SSH_FXP_HANDLE);
                    w.put_u32(id);
                    w.put_bytes(&hkey);
                    w.finish()
                }
                Err(e) => io_err_to_status(id, e),
            }
        }

        SSH_FXP_READDIR => {
            let Ok(hkey) = r.get_bytes() else {
                return status_packet(id, SSH_FX_BAD_MESSAGE, "bad readdir handle");
            };
            match state.handles.get_mut(hkey) {
                Some(Handle::Dir { entries, cursor }) => {
                    if *cursor >= entries.len() {
                        return status_packet(id, SSH_FX_EOF, "EOF");
                    }
                    let end = (*cursor + READDIR_BATCH_SIZE).min(entries.len());
                    let slice = &entries[*cursor..end];
                    *cursor = end;

                    let mut w = Writer::new(SSH_FXP_NAME);
                    w.put_u32(id);
                    w.put_u32(slice.len() as u32);
                    for (name, meta) in slice {
                        w.put_str(name);
                        w.put_str(&format_longname(name, meta));
                        w.put_metadata(meta);
                    }
                    w.finish()
                }
                _ => status_packet(id, SSH_FX_FAILURE, "invalid dir handle"),
            }
        }

        SSH_FXP_OPEN => {
            let Ok(raw) = r.get_str() else {
                return status_packet(id, SSH_FX_BAD_MESSAGE, "bad open path");
            };
            let Ok(pflags) = r.get_u32() else {
                return status_packet(id, SSH_FX_BAD_MESSAGE, "bad open flags");
            };
            let perms = r.get_attrs_permissions().ok().flatten();
            let target = resolve_path(&raw);

            let mut opts = OpenOptions::new();
            opts.read(pflags & SSH_FXF_READ != 0);
            opts.write(pflags & SSH_FXF_WRITE != 0);
            opts.append(pflags & SSH_FXF_APPEND != 0);
            if pflags & SSH_FXF_CREAT != 0 {
                if pflags & SSH_FXF_EXCL != 0 {
                    opts.create_new(true);
                } else {
                    opts.create(true);
                }
            }
            opts.truncate(pflags & SSH_FXF_TRUNC != 0);

            match opts.open(&target) {
                Ok(file) => {
                    if let Some(mode) = perms {
                        let _ = apply_mode(&target, mode);
                    }
                    let hkey = state.alloc_handle(Handle::File(file));
                    let mut w = Writer::new(SSH_FXP_HANDLE);
                    w.put_u32(id);
                    w.put_bytes(&hkey);
                    w.finish()
                }
                Err(e) => io_err_to_status(id, e),
            }
        }

        SSH_FXP_READ => {
            let Ok(hkey) = r.get_bytes() else {
                return status_packet(id, SSH_FX_BAD_MESSAGE, "bad read handle");
            };
            let (Ok(offset), Ok(len)) = (r.get_u64(), r.get_u32()) else {
                return status_packet(id, SSH_FX_BAD_MESSAGE, "bad read args");
            };
            let want = (len as usize).min(256 * 1024);
            if state.read_buf.len() < want {
                state.read_buf.resize(want, 0);
            }
            match state.handles.get_mut(hkey) {
                Some(Handle::File(f)) => {
                    if let Err(e) = f.seek(SeekFrom::Start(offset)) {
                        return io_err_to_status(id, e);
                    }
                    match f.read(&mut state.read_buf[..want]) {
                        Ok(0) => status_packet(id, SSH_FX_EOF, "EOF"),
                        Ok(n) => {
                            let mut w = Writer::new(SSH_FXP_DATA);
                            w.put_u32(id);
                            w.put_bytes(&state.read_buf[..n]);
                            w.finish()
                        }
                        Err(e) => io_err_to_status(id, e),
                    }
                }
                _ => status_packet(id, SSH_FX_FAILURE, "invalid file handle"),
            }
        }

        SSH_FXP_WRITE => {
            let Ok(hkey) = r.get_bytes() else {
                return status_packet(id, SSH_FX_BAD_MESSAGE, "bad write handle");
            };
            let (Ok(offset), Ok(data)) = (r.get_u64(), r.get_bytes()) else {
                return status_packet(id, SSH_FX_BAD_MESSAGE, "bad write args");
            };
            match state.handles.get_mut(hkey) {
                Some(Handle::File(f)) => {
                    if let Err(e) = f.seek(SeekFrom::Start(offset)) {
                        return io_err_to_status(id, e);
                    }
                    match f.write_all(data) {
                        Ok(()) => status_packet(id, SSH_FX_OK, "ok"),
                        Err(e) => io_err_to_status(id, e),
                    }
                }
                _ => status_packet(id, SSH_FX_FAILURE, "invalid file handle"),
            }
        }

        SSH_FXP_CLOSE => {
            let Ok(hkey) = r.get_bytes() else {
                return status_packet(id, SSH_FX_BAD_MESSAGE, "bad close handle");
            };
            state.handles.remove(hkey);
            status_packet(id, SSH_FX_OK, "ok")
        }

        SSH_FXP_MKDIR => {
            let Ok(raw) = r.get_str() else {
                return status_packet(id, SSH_FX_BAD_MESSAGE, "bad mkdir path");
            };
            let perms = r.get_attrs_permissions().ok().flatten();
            let target = resolve_path(&raw);
            match fs::create_dir(&target) {
                Ok(()) => {
                    if let Some(mode) = perms {
                        let _ = apply_mode(&target, mode);
                    }
                    status_packet(id, SSH_FX_OK, "ok")
                }
                Err(e) => io_err_to_status(id, e),
            }
        }

        SSH_FXP_RMDIR => {
            let Ok(raw) = r.get_str() else {
                return status_packet(id, SSH_FX_BAD_MESSAGE, "bad rmdir path");
            };
            match fs::remove_dir(resolve_path(&raw)) {
                Ok(()) => status_packet(id, SSH_FX_OK, "ok"),
                Err(e) => io_err_to_status(id, e),
            }
        }

        SSH_FXP_REMOVE => {
            let Ok(raw) = r.get_str() else {
                return status_packet(id, SSH_FX_BAD_MESSAGE, "bad remove path");
            };
            match fs::remove_file(resolve_path(&raw)) {
                Ok(()) => status_packet(id, SSH_FX_OK, "ok"),
                Err(e) => io_err_to_status(id, e),
            }
        }

        SSH_FXP_RENAME => {
            let (Ok(old_raw), Ok(new_raw)) = (r.get_str(), r.get_str()) else {
                return status_packet(id, SSH_FX_BAD_MESSAGE, "bad rename args");
            };
            match fs::rename(resolve_path(&old_raw), resolve_path(&new_raw)) {
                Ok(()) => status_packet(id, SSH_FX_OK, "ok"),
                Err(e) => io_err_to_status(id, e),
            }
        }

        SSH_FXP_SETSTAT => {
            let Ok(raw) = r.get_str() else {
                return status_packet(id, SSH_FX_BAD_MESSAGE, "bad setstat path");
            };
            let Ok(perms) = r.get_attrs_permissions() else {
                return status_packet(id, SSH_FX_BAD_MESSAGE, "bad setstat attrs");
            };
            let target = resolve_path(&raw);
            if let Some(mode) = perms {
                if let Err(e) = apply_mode(&target, mode) {
                    return io_err_to_status(id, e);
                }
            }
            status_packet(id, SSH_FX_OK, "ok")
        }

        SSH_FXP_READLINK => {
            let Ok(raw) = r.get_str() else {
                return status_packet(id, SSH_FX_BAD_MESSAGE, "bad readlink path");
            };
            match fs::read_link(resolve_path(&raw)) {
                Ok(dest) => {
                    let s = dest.to_string_lossy();
                    let mut w = Writer::new(SSH_FXP_NAME);
                    w.put_u32(id);
                    w.put_u32(1);
                    w.put_str(&s);
                    w.put_str(&s);
                    w.put_u32(0);
                    w.finish()
                }
                Err(e) => io_err_to_status(id, e),
            }
        }

        SSH_FXP_SYMLINK => {
            // OpenSSH sftp-server order: target_path first, link_path second.
            let (Ok(target_raw), Ok(link_raw)) = (r.get_str(), r.get_str()) else {
                return status_packet(id, SSH_FX_BAD_MESSAGE, "bad symlink args");
            };
            match create_symlink(Path::new(&target_raw), resolve_path(&link_raw)) {
                Ok(()) => status_packet(id, SSH_FX_OK, "ok"),
                Err(e) => io_err_to_status(id, e),
            }
        }

        _ => status_packet(id, SSH_FX_OP_UNSUPPORTED, "unsupported operation"),
    }
}

fn main() {
    if env::args().any(|a| a == "--version" || a == "-V") {
        println!("portico-sftp-helper 0.1.0");
        return;
    }

    let stdin = io::stdin();
    let stdout = io::stdout();
    let mut reader = BufReader::with_capacity(64 * 1024, stdin.lock());
    let mut writer = BufWriter::with_capacity(64 * 1024, stdout.lock());
    let mut state = ServerState::new();
    let mut len_buf = [0u8; 4];

    while reader.read_exact(&mut len_buf).is_ok() {
        let pkt_len = u32::from_be_bytes(len_buf) as usize;
        if pkt_len == 0 || pkt_len > MAX_PACKET_SIZE {
            break;
        }
        let mut payload = vec![0u8; pkt_len];
        if reader.read_exact(&mut payload).is_err() {
            break;
        }
        let resp = handle_packet(&mut state, &payload);
        if writer.write_all(&resp).is_err() || writer.flush().is_err() {
            break;
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn init_and_realpath_roundtrip() {
        let mut st = ServerState::new();
        let mut init = Writer::new(SSH_FXP_INIT);
        init.put_u32(3);
        let init_pkt = init.finish();
        let resp = handle_packet(&mut st, &init_pkt[4..]);
        assert_eq!(resp[4], SSH_FXP_VERSION);
        assert_eq!(u32::from_be_bytes([resp[5], resp[6], resp[7], resp[8]]), 3);

        let mut rp = Writer::new(SSH_FXP_REALPATH);
        rp.put_u32(7);
        rp.put_str(".");
        let rp_pkt = rp.finish();
        let rp_resp = handle_packet(&mut st, &rp_pkt[4..]);
        assert_eq!(rp_resp[4], SSH_FXP_NAME);
        assert_eq!(u32::from_be_bytes([rp_resp[5], rp_resp[6], rp_resp[7], rp_resp[8]]), 7);
    }
}
