use std::time::Duration;

use russh::{Channel, ChannelMsg, client};

use crate::sftp::wire::{
    SSH_FX_EOF, SSH_FX_NO_SUCH_FILE, SSH_FX_OK, SSH_FX_PERMISSION_DENIED, SSH_FXF_CREAT,
    SSH_FXF_READ, SSH_FXF_TRUNC, SSH_FXF_WRITE, SSH_FXP_ATTRS, SSH_FXP_CLOSE, SSH_FXP_DATA,
    SSH_FXP_FSTAT, SSH_FXP_HANDLE, SSH_FXP_INIT, SSH_FXP_LSTAT, SSH_FXP_MKDIR, SSH_FXP_NAME,
    SSH_FXP_OPEN, SSH_FXP_OPENDIR, SSH_FXP_READ, SSH_FXP_READDIR, SSH_FXP_READLINK,
    SSH_FXP_REALPATH, SSH_FXP_REMOVE, SSH_FXP_RENAME, SSH_FXP_RMDIR, SSH_FXP_SETSTAT,
    SSH_FXP_STAT, SSH_FXP_STATUS, SSH_FXP_SYMLINK, SSH_FXP_VERSION, SSH_FXP_WRITE, SftpAttrs,
    SftpNameItem, WireReader, WireWriter, join_remote_path,
};
use crate::{CoreError, CoreResult};

/// Lightweight async SFTP v3 client multiplexed directly over a `russh` session channel.
pub struct SftpClient {
    channel: Channel<client::Msg>,
    rx_buf: Vec<u8>,
    next_id: u32,
    io_timeout: Duration,
}

impl SftpClient {
    pub async fn start(channel: Channel<client::Msg>, timeout: Duration) -> CoreResult<Self> {
        tokio::time::timeout(timeout, channel.request_subsystem(true, "sftp"))
            .await
            .map_err(|_| CoreError::Ssh("SFTP subsystem request timed out".into()))?
            .map_err(|e| CoreError::Ssh(format!("remote host does not support SFTP subsystem: {e}")))?;
        Self::handshake(channel, timeout).await
    }

    /// Starts an SFTP v3 session over an injected helper executable (e.g. `~/.portico/bin/portico-sftp-server`).
    pub async fn start_on_exec(
        channel: Channel<client::Msg>,
        command: &str,
        timeout: Duration,
    ) -> CoreResult<Self> {
        tokio::time::timeout(timeout, channel.exec(true, command.as_bytes()))
            .await
            .map_err(|_| CoreError::Ssh("SFTP helper exec timed out".into()))?
            .map_err(|e| CoreError::Ssh(format!("SFTP helper exec failed: {e}")))?;
        Self::handshake(channel, timeout).await
    }

    async fn handshake(channel: Channel<client::Msg>, timeout: Duration) -> CoreResult<Self> {
        let mut client = Self {
            channel,
            rx_buf: Vec::with_capacity(64 * 1024),
            next_id: 1,
            io_timeout: timeout,
        };

        // Send SSH_FXP_INIT (version 3)
        let mut init = WireWriter::new(SSH_FXP_INIT);
        init.put_u32(3);
        client.send_packet(init.finish()).await?;

        let resp = client.recv_packet().await?;
        let mut r = WireReader::new(&resp);
        let ptype = r.get_u8()?;
        if ptype != SSH_FXP_VERSION {
            return Err(CoreError::Ssh(format!(
                "unexpected SFTP handshake packet type {ptype}"
            )));
        }
        let _server_version = r.get_u32()?;
        Ok(client)
    }

    fn alloc_id(&mut self) -> u32 {
        let id = self.next_id;
        self.next_id = self.next_id.wrapping_add(1).max(1);
        id
    }

    async fn send_packet(&mut self, bytes: Vec<u8>) -> CoreResult<()> {
        tokio::time::timeout(self.io_timeout, self.channel.data(bytes.as_slice()))
            .await
            .map_err(|_| CoreError::Ssh("SFTP write timed out".into()))?
            .map_err(|e| CoreError::Ssh(format!("SFTP write failed: {e}")))
    }

    async fn recv_packet(&mut self) -> CoreResult<Vec<u8>> {
        tokio::time::timeout(self.io_timeout, async {
            loop {
                if self.rx_buf.len() >= 4 {
                    let pkt_len = u32::from_be_bytes([
                        self.rx_buf[0],
                        self.rx_buf[1],
                        self.rx_buf[2],
                        self.rx_buf[3],
                    ]) as usize;
                    if pkt_len > 32 * 1024 * 1024 {
                        return Err(CoreError::Ssh(format!(
                            "SFTP packet exceeds safety limit ({pkt_len} bytes)"
                        )));
                    }
                    if self.rx_buf.len() >= 4 + pkt_len {
                        let rest = self.rx_buf.split_off(4 + pkt_len);
                        let mut frame = std::mem::replace(&mut self.rx_buf, rest);
                        frame.drain(0..4);
                        return Ok(frame);
                    }
                }

                match self.channel.wait().await {
                    Some(ChannelMsg::Data { data }) => {
                        self.rx_buf.extend_from_slice(&data);
                    }
                    Some(ChannelMsg::ExtendedData { .. }) => {}
                    Some(ChannelMsg::Eof) | Some(ChannelMsg::Close) | None => {
                        return Err(CoreError::Ssh("SFTP channel closed unexpectedly".into()));
                    }
                    _ => {}
                }
            }
        })
        .await
        .map_err(|_| CoreError::Ssh("SFTP read timed out".into()))?
    }

    fn status_to_err(code: u32, message: String) -> CoreError {
        match code {
            SSH_FX_NO_SUCH_FILE => CoreError::NotFound(if message.is_empty() {
                "remote path not found".into()
            } else {
                message
            }),
            SSH_FX_PERMISSION_DENIED => CoreError::Ssh(format!(
                "permission denied: {}",
                if message.is_empty() { "access denied" } else { &message }
            )),
            _ => CoreError::Ssh(if message.is_empty() {
                format!("SFTP error code {code}")
            } else {
                format!("SFTP error ({code}): {message}")
            }),
        }
    }

    async fn expect_ok(&mut self, expected_id: u32) -> CoreResult<()> {
        let pkt = self.recv_packet().await?;
        let mut r = WireReader::new(&pkt);
        let ptype = r.get_u8()?;
        let id = r.get_u32()?;
        if id != expected_id {
            return Err(CoreError::Ssh(format!("SFTP id mismatch: got {id}, want {expected_id}")));
        }
        if ptype != SSH_FXP_STATUS {
            return Err(CoreError::Ssh(format!("expected SFTP STATUS, got {ptype}")));
        }
        let code = r.get_u32()?;
        let msg = r.get_str().unwrap_or_default();
        if code == SSH_FX_OK {
            Ok(())
        } else {
            Err(Self::status_to_err(code, msg))
        }
    }

    async fn expect_handle(&mut self, expected_id: u32) -> CoreResult<Vec<u8>> {
        let pkt = self.recv_packet().await?;
        let mut r = WireReader::new(&pkt);
        let ptype = r.get_u8()?;
        let id = r.get_u32()?;
        if id != expected_id {
            return Err(CoreError::Ssh(format!("SFTP id mismatch: got {id}, want {expected_id}")));
        }
        match ptype {
            SSH_FXP_HANDLE => r.get_bytes(),
            SSH_FXP_STATUS => {
                let code = r.get_u32()?;
                let msg = r.get_str().unwrap_or_default();
                Err(Self::status_to_err(code, msg))
            }
            _ => Err(CoreError::Ssh(format!("unexpected SFTP response {ptype}"))),
        }
    }

    async fn expect_attrs(&mut self, expected_id: u32) -> CoreResult<SftpAttrs> {
        let pkt = self.recv_packet().await?;
        let mut r = WireReader::new(&pkt);
        let ptype = r.get_u8()?;
        let id = r.get_u32()?;
        if id != expected_id {
            return Err(CoreError::Ssh(format!("SFTP id mismatch: got {id}, want {expected_id}")));
        }
        match ptype {
            SSH_FXP_ATTRS => r.get_attrs(),
            SSH_FXP_STATUS => {
                let code = r.get_u32()?;
                let msg = r.get_str().unwrap_or_default();
                Err(Self::status_to_err(code, msg))
            }
            _ => Err(CoreError::Ssh(format!("unexpected SFTP response {ptype}"))),
        }
    }

    async fn expect_names(&mut self, expected_id: u32) -> CoreResult<Option<Vec<SftpNameItem>>> {
        let pkt = self.recv_packet().await?;
        let mut r = WireReader::new(&pkt);
        let ptype = r.get_u8()?;
        let id = r.get_u32()?;
        if id != expected_id {
            return Err(CoreError::Ssh(format!("SFTP id mismatch: got {id}, want {expected_id}")));
        }
        match ptype {
            SSH_FXP_NAME => {
                let count = r.get_u32()? as usize;
                let mut out = Vec::with_capacity(count);
                for _ in 0..count {
                    let filename = r.get_str()?;
                    let longname = r.get_str()?;
                    let attrs = r.get_attrs()?;
                    out.push(SftpNameItem {
                        filename,
                        longname,
                        attrs,
                    });
                }
                Ok(Some(out))
            }
            SSH_FXP_STATUS => {
                let code = r.get_u32()?;
                let msg = r.get_str().unwrap_or_default();
                if code == SSH_FX_EOF {
                    Ok(None)
                } else {
                    Err(Self::status_to_err(code, msg))
                }
            }
            _ => Err(CoreError::Ssh(format!("unexpected SFTP response {ptype}"))),
        }
    }

    pub async fn realpath(&mut self, path: &str) -> CoreResult<String> {
        let id = self.alloc_id();
        let mut w = WireWriter::new(SSH_FXP_REALPATH);
        w.put_u32(id);
        w.put_str(path);
        self.send_packet(w.finish()).await?;
        let names = self
            .expect_names(id)
            .await?
            .ok_or_else(|| CoreError::NotFound(path.to_string()))?;
        names
            .into_iter()
            .next()
            .map(|n| n.filename)
            .ok_or_else(|| CoreError::NotFound(path.to_string()))
    }

    pub async fn stat(&mut self, path: &str) -> CoreResult<SftpAttrs> {
        let id = self.alloc_id();
        let mut w = WireWriter::new(SSH_FXP_STAT);
        w.put_u32(id);
        w.put_str(path);
        self.send_packet(w.finish()).await?;
        self.expect_attrs(id).await
    }

    pub async fn lstat(&mut self, path: &str) -> CoreResult<SftpAttrs> {
        let id = self.alloc_id();
        let mut w = WireWriter::new(SSH_FXP_LSTAT);
        w.put_u32(id);
        w.put_str(path);
        self.send_packet(w.finish()).await?;
        self.expect_attrs(id).await
    }

    pub async fn fstat(&mut self, handle: &[u8]) -> CoreResult<SftpAttrs> {
        let id = self.alloc_id();
        let mut w = WireWriter::new(SSH_FXP_FSTAT);
        w.put_u32(id);
        w.put_bytes(handle);
        self.send_packet(w.finish()).await?;
        self.expect_attrs(id).await
    }

    pub async fn readlink(&mut self, path: &str) -> CoreResult<String> {
        let id = self.alloc_id();
        let mut w = WireWriter::new(SSH_FXP_READLINK);
        w.put_u32(id);
        w.put_str(path);
        self.send_packet(w.finish()).await?;
        let names = self
            .expect_names(id)
            .await?
            .ok_or_else(|| CoreError::NotFound(path.to_string()))?;
        names
            .into_iter()
            .next()
            .map(|n| n.filename)
            .ok_or_else(|| CoreError::NotFound(path.to_string()))
    }

    /// OpenSSH SFTP v3 `SSH_FXP_SYMLINK`: `linkpath` first? Note OpenSSH reverses RFC order
    /// (`targetpath` first, then `linkpath`), matching OpenSSH `sftp-server.c`!
    pub async fn symlink(&mut self, target_path: &str, link_path: &str) -> CoreResult<()> {
        let id = self.alloc_id();
        let mut w = WireWriter::new(SSH_FXP_SYMLINK);
        w.put_u32(id);
        w.put_str(target_path);
        w.put_str(link_path);
        self.send_packet(w.finish()).await?;
        self.expect_ok(id).await
    }

    pub async fn set_permissions(&mut self, path: &str, mode: u32) -> CoreResult<()> {
        let id = self.alloc_id();
        let mut w = WireWriter::new(SSH_FXP_SETSTAT);
        w.put_u32(id);
        w.put_str(path);
        w.put_permissions_attrs(mode);
        self.send_packet(w.finish()).await?;
        self.expect_ok(id).await
    }

    pub async fn mkdir(&mut self, path: &str) -> CoreResult<()> {
        let id = self.alloc_id();
        let mut w = WireWriter::new(SSH_FXP_MKDIR);
        w.put_u32(id);
        w.put_str(path);
        w.put_empty_attrs();
        self.send_packet(w.finish()).await?;
        self.expect_ok(id).await
    }

    pub async fn mkdir_all(&mut self, path: &str) -> CoreResult<()> {
        let mut current = String::new();
        for part in path.split('/').filter(|s| !s.is_empty()) {
            current.push('/');
            current.push_str(part);
            if self.stat(&current).await.is_err() {
                let _ = self.mkdir(&current).await;
            }
        }
        Ok(())
    }

    pub async fn rmdir(&mut self, path: &str) -> CoreResult<()> {
        let id = self.alloc_id();
        let mut w = WireWriter::new(SSH_FXP_RMDIR);
        w.put_u32(id);
        w.put_str(path);
        self.send_packet(w.finish()).await?;
        self.expect_ok(id).await
    }

    pub async fn remove(&mut self, path: &str) -> CoreResult<()> {
        let id = self.alloc_id();
        let mut w = WireWriter::new(SSH_FXP_REMOVE);
        w.put_u32(id);
        w.put_str(path);
        self.send_packet(w.finish()).await?;
        self.expect_ok(id).await
    }

    pub async fn rename(&mut self, old_path: &str, new_path: &str) -> CoreResult<()> {
        let id = self.alloc_id();
        let mut w = WireWriter::new(SSH_FXP_RENAME);
        w.put_u32(id);
        w.put_str(old_path);
        w.put_str(new_path);
        self.send_packet(w.finish()).await?;
        match self.expect_ok(id).await {
            Ok(()) => Ok(()),
            Err(_) => {
                // Standard SFTP v3 RENAME fails if target exists; remove target & retry atomically.
                let _ = self.remove(new_path).await;
                let id2 = self.alloc_id();
                let mut w2 = WireWriter::new(SSH_FXP_RENAME);
                w2.put_u32(id2);
                w2.put_str(old_path);
                w2.put_str(new_path);
                self.send_packet(w2.finish()).await?;
                self.expect_ok(id2).await
            }
        }
    }

    pub async fn list_dir(&mut self, path: &str) -> CoreResult<Vec<SftpNameItem>> {
        let id = self.alloc_id();
        let mut w = WireWriter::new(SSH_FXP_OPENDIR);
        w.put_u32(id);
        w.put_str(path);
        self.send_packet(w.finish()).await?;
        let handle = self.expect_handle(id).await?;

        let mut all = Vec::new();
        let read_res = loop {
            let rid = self.alloc_id();
            let mut rw = WireWriter::new(SSH_FXP_READDIR);
            rw.put_u32(rid);
            rw.put_bytes(&handle);
            self.send_packet(rw.finish()).await?;
            match self.expect_names(rid).await {
                Ok(Some(batch)) => {
                    for item in batch {
                        if item.filename != "." && item.filename != ".." {
                            all.push(item);
                        }
                    }
                }
                Ok(None) => break Ok(()),
                Err(e) => break Err(e),
            }
        };

        let _ = self.close(&handle).await;
        read_res?;
        Ok(all)
    }

    pub async fn remove_recursive(&mut self, path: &str) -> CoreResult<()> {
        let attrs = self.lstat(path).await?;
        if attrs.is_dir() && !attrs.is_symlink() {
            let items = self.list_dir(path).await?;
            for item in items {
                let child = join_remote_path(path, &item.filename);
                Box::pin(self.remove_recursive(&child)).await?;
            }
            self.rmdir(path).await
        } else {
            self.remove(path).await
        }
    }

    pub async fn open_read(&mut self, path: &str) -> CoreResult<Vec<u8>> {
        let id = self.alloc_id();
        let mut w = WireWriter::new(SSH_FXP_OPEN);
        w.put_u32(id);
        w.put_str(path);
        w.put_u32(SSH_FXF_READ);
        w.put_empty_attrs();
        self.send_packet(w.finish()).await?;
        self.expect_handle(id).await
    }

    /// Opens a remote file for writing; when `truncate` is false, preserves existing bytes for resume.
    pub async fn open_write(&mut self, path: &str, truncate: bool) -> CoreResult<Vec<u8>> {
        let id = self.alloc_id();
        let mut w = WireWriter::new(SSH_FXP_OPEN);
        w.put_u32(id);
        w.put_str(path);
        let flags = if truncate {
            SSH_FXF_WRITE | SSH_FXF_CREAT | SSH_FXF_TRUNC
        } else {
            SSH_FXF_WRITE | SSH_FXF_CREAT
        };
        w.put_u32(flags);
        w.put_empty_attrs();
        self.send_packet(w.finish()).await?;
        self.expect_handle(id).await
    }

    pub async fn read_chunk(&mut self, handle: &[u8], offset: u64, len: u32) -> CoreResult<Option<Vec<u8>>> {
        let id = self.alloc_id();
        let mut w = WireWriter::new(SSH_FXP_READ);
        w.put_u32(id);
        w.put_bytes(handle);
        w.put_u64(offset);
        w.put_u32(len);
        self.send_packet(w.finish()).await?;

        let pkt = self.recv_packet().await?;
        let mut r = WireReader::new(&pkt);
        let ptype = r.get_u8()?;
        let rid = r.get_u32()?;
        if rid != id {
            return Err(CoreError::Ssh("SFTP READ id mismatch".into()));
        }
        match ptype {
            SSH_FXP_DATA => Ok(Some(r.get_bytes()?)),
            SSH_FXP_STATUS => {
                let code = r.get_u32()?;
                let msg = r.get_str().unwrap_or_default();
                if code == SSH_FX_EOF {
                    Ok(None)
                } else {
                    Err(Self::status_to_err(code, msg))
                }
            }
            _ => Err(CoreError::Ssh(format!("unexpected SFTP READ response {ptype}"))),
        }
    }

    /// Maximum payload per single `SSH_FXP_WRITE` packet so the framed message stays well below
    /// OpenSSH `sftp-server`'s `SFTP_MAX_MSG_LENGTH` (256 KiB).
    const MAX_WRITE_PACKET_PAYLOAD: usize = 64 * 1024;

    pub async fn write_chunk(&mut self, handle: &[u8], offset: u64, data: &[u8]) -> CoreResult<()> {
        if data.is_empty() {
            return Ok(());
        }
        let mut cursor = 0usize;
        while cursor < data.len() {
            let end = (cursor + Self::MAX_WRITE_PACKET_PAYLOAD).min(data.len());
            let slice = &data[cursor..end];
            let id = self.alloc_id();
            let mut w = WireWriter::new(SSH_FXP_WRITE);
            w.put_u32(id);
            w.put_bytes(handle);
            w.put_u64(offset + cursor as u64);
            w.put_bytes(slice);
            self.send_packet(w.finish()).await?;
            self.expect_ok(id).await?;
            cursor = end;
        }
        Ok(())
    }

    /// Sends a single `SSH_FXP_READ` request without waiting for the response (for pipelining).
    pub async fn send_read_packet(&mut self, handle: &[u8], offset: u64, len: u32) -> CoreResult<u32> {
        let id = self.alloc_id();
        let mut w = WireWriter::new(SSH_FXP_READ);
        w.put_u32(id);
        w.put_bytes(handle);
        w.put_u64(offset);
        w.put_u32(len);
        self.send_packet(w.finish()).await?;
        Ok(id)
    }

    /// Receives the next `SSH_FXP_DATA` or `SSH_FXP_STATUS` response for a pipelined read.
    /// Returns `(request_id, Some(bytes))` on data or `(request_id, None)` on EOF.
    pub async fn recv_read_any(&mut self) -> CoreResult<(u32, Option<Vec<u8>>)> {
        let pkt = self.recv_packet().await?;
        let mut r = WireReader::new(&pkt);
        let ptype = r.get_u8()?;
        let rid = r.get_u32()?;
        match ptype {
            SSH_FXP_DATA => Ok((rid, Some(r.get_bytes()?))),
            SSH_FXP_STATUS => {
                let code = r.get_u32()?;
                let msg = r.get_str().unwrap_or_default();
                if code == SSH_FX_EOF {
                    Ok((rid, None))
                } else {
                    Err(Self::status_to_err(code, msg))
                }
            }
            _ => Err(CoreError::Ssh(format!("unexpected SFTP READ response {ptype}"))),
        }
    }

    /// Sends a single `SSH_FXP_WRITE` request (`<= 64 KiB`) without waiting for `SSH_FXP_STATUS`.
    pub async fn send_write_packet(&mut self, handle: &[u8], offset: u64, data: &[u8]) -> CoreResult<u32> {
        if data.len() > Self::MAX_WRITE_PACKET_PAYLOAD {
            return Err(CoreError::InvalidInput(format!(
                "pipelined SFTP write payload ({} bytes) exceeds 64 KiB cap",
                data.len()
            )));
        }
        let id = self.alloc_id();
        let mut w = WireWriter::new(SSH_FXP_WRITE);
        w.put_u32(id);
        w.put_bytes(handle);
        w.put_u64(offset);
        w.put_bytes(data);
        self.send_packet(w.finish()).await?;
        Ok(id)
    }

    /// Receives the next `SSH_FXP_STATUS` packet for a pipelined write and validates `SSH_FX_OK`.
    pub async fn recv_status_any(&mut self) -> CoreResult<u32> {
        let pkt = self.recv_packet().await?;
        let mut r = WireReader::new(&pkt);
        let ptype = r.get_u8()?;
        let id = r.get_u32()?;
        if ptype != SSH_FXP_STATUS {
            return Err(CoreError::Ssh(format!("expected SFTP STATUS, got {ptype}")));
        }
        let code = r.get_u32()?;
        let msg = r.get_str().unwrap_or_default();
        if code == SSH_FX_OK {
            Ok(id)
        } else {
            Err(Self::status_to_err(code, msg))
        }
    }

    pub async fn close(&mut self, handle: &[u8]) -> CoreResult<()> {
        let id = self.alloc_id();
        let mut w = WireWriter::new(SSH_FXP_CLOSE);
        w.put_u32(id);
        w.put_bytes(handle);
        self.send_packet(w.finish()).await?;
        self.expect_ok(id).await
    }
}
