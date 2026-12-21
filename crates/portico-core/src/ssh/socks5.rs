use std::net::{Ipv4Addr, Ipv6Addr};
use std::sync::Arc;
use std::time::Duration;

use portico_protocol::Host;
use tokio::io::{AsyncRead, AsyncReadExt, AsyncWrite, AsyncWriteExt, copy_bidirectional};
use uuid::Uuid;

use crate::ssh::{ResolvedAuth, SshSessionPool};

const SOCKS5_VERSION: u8 = 0x05;
const AUTH_NO_AUTH: u8 = 0x00;
const AUTH_NO_ACCEPTABLE: u8 = 0xFF;
const CMD_CONNECT: u8 = 0x01;
const ATYP_IPV4: u8 = 0x01;
const ATYP_DOMAIN: u8 = 0x03;
const ATYP_IPV6: u8 = 0x04;

const REP_SUCCEEDED: u8 = 0x00;
const REP_GENERAL_FAILURE: u8 = 0x01;
const REP_HOST_UNREACHABLE: u8 = 0x04;
const REP_CMD_NOT_SUPPORTED: u8 = 0x07;
const REP_ATYP_NOT_SUPPORTED: u8 = 0x08;

/// Parsed destination requested by a SOCKS5 `CONNECT` client.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Socks5Target {
    pub host: String,
    pub port: u16,
}

/// Performs RFC 1928 SOCKS5 No-Auth handshake and `CONNECT` request parsing on `stream`.
/// Returns `Ok(Socks5Target)` on valid CONNECT, or sends an appropriate RFC 1928 error reply.
pub async fn handshake_socks5<S>(stream: &mut S) -> std::io::Result<Socks5Target>
where
    S: AsyncRead + AsyncWrite + Unpin,
{
    // 1. Greeting: [VER, NMETHODS, METHODS...]
    let mut header = [0u8; 2];
    stream.read_exact(&mut header).await?;
    if header[0] != SOCKS5_VERSION {
        return Err(std::io::Error::new(
            std::io::ErrorKind::InvalidData,
            format!("unsupported SOCKS version: {}", header[0]),
        ));
    }
    let nmethods = header[1] as usize;
    let mut methods = vec![0u8; nmethods];
    stream.read_exact(&mut methods).await?;

    if !methods.contains(&AUTH_NO_AUTH) {
        let _ = stream.write_all(&[SOCKS5_VERSION, AUTH_NO_ACCEPTABLE]).await;
        let _ = stream.flush().await;
        return Err(std::io::Error::new(
            std::io::ErrorKind::PermissionDenied,
            "SOCKS5 client does not support no-auth method",
        ));
    }
    stream.write_all(&[SOCKS5_VERSION, AUTH_NO_AUTH]).await?;
    stream.flush().await?;

    // 2. Request: [VER, CMD, RSV, ATYP, DST.ADDR, DST.PORT]
    let mut req = [0u8; 4];
    stream.read_exact(&mut req).await?;
    if req[0] != SOCKS5_VERSION {
        return Err(std::io::Error::new(
            std::io::ErrorKind::InvalidData,
            "invalid SOCKS5 request version",
        ));
    }
    if req[1] != CMD_CONNECT {
        send_reply(stream, REP_CMD_NOT_SUPPORTED).await?;
        return Err(std::io::Error::new(
            std::io::ErrorKind::Unsupported,
            format!("unsupported SOCKS5 command: {}", req[1]),
        ));
    }

    let host = match req[3] {
        ATYP_IPV4 => {
            let mut buf = [0u8; 4];
            stream.read_exact(&mut buf).await?;
            Ipv4Addr::from(buf).to_string()
        }
        ATYP_DOMAIN => {
            let mut len = [0u8; 1];
            stream.read_exact(&mut len).await?;
            let mut domain = vec![0u8; len[0] as usize];
            stream.read_exact(&mut domain).await?;
            String::from_utf8(domain).map_err(|_| {
                std::io::Error::new(std::io::ErrorKind::InvalidData, "invalid UTF-8 domain")
            })?
        }
        ATYP_IPV6 => {
            let mut buf = [0u8; 16];
            stream.read_exact(&mut buf).await?;
            Ipv6Addr::from(buf).to_string()
        }
        other => {
            send_reply(stream, REP_ATYP_NOT_SUPPORTED).await?;
            return Err(std::io::Error::new(
                std::io::ErrorKind::InvalidData,
                format!("unsupported SOCKS5 address type: {other}"),
            ));
        }
    };

    let mut port_buf = [0u8; 2];
    stream.read_exact(&mut port_buf).await?;
    let port = u16::from_be_bytes(port_buf);

    Ok(Socks5Target { host, port })
}

pub async fn send_reply<S>(stream: &mut S, rep: u8) -> std::io::Result<()>
where
    S: AsyncWrite + Unpin,
{
    // [VER=5, REP, RSV=0, ATYP=IPv4, 0.0.0.0, port=0]
    let reply = [SOCKS5_VERSION, rep, 0x00, ATYP_IPV4, 0, 0, 0, 0, 0, 0];
    stream.write_all(&reply).await?;
    stream.flush().await
}

/// Handles a single accepted local TCP connection on a dynamic SOCKS5 (`-D`) listener,
/// forwarding the requested destination over an SSH `direct-tcpip` channel on `pool`.
#[allow(clippy::too_many_arguments)]
pub async fn serve_socks5_connection<S>(
    mut client: S,
    pool: Arc<SshSessionPool>,
    host: Host,
    endpoint_id: Uuid,
    endpoint_addr: String,
    endpoint_port: u16,
    auth: ResolvedAuth,
) where
    S: AsyncRead + AsyncWrite + Unpin,
{
    let target = match tokio::time::timeout(Duration::from_secs(10), handshake_socks5(&mut client))
        .await
    {
        Ok(Ok(t)) => t,
        _ => return,
    };

    match pool
        .open_direct_tcpip(
            &host,
            endpoint_id,
            &endpoint_addr,
            endpoint_port,
            &auth,
            &target.host,
            target.port,
            Duration::from_secs(12),
        )
        .await
    {
        Ok(channel) => {
            if send_reply(&mut client, REP_SUCCEEDED).await.is_ok() {
                let mut ssh_stream = channel.into_stream();
                let _ = copy_bidirectional(&mut client, &mut ssh_stream).await;
            }
        }
        Err(err) => {
            let rep = if err.to_string().contains("unreachable") {
                REP_HOST_UNREACHABLE
            } else {
                REP_GENERAL_FAILURE
            };
            let _ = send_reply(&mut client, rep).await;
        }
    }
}

#[cfg(test)]
mod tests {
    use tokio::io::duplex;

    use super::*;

    #[tokio::test]
    async fn parses_socks5_ipv4_domain_and_ipv6_requests() {
        // Domain request: example.com:443
        let (mut client, mut server) = duplex(256);
        let srv = tokio::spawn(async move { handshake_socks5(&mut server).await });

        client.write_all(&[0x05, 0x01, 0x00]).await.unwrap();
        let mut method_resp = [0u8; 2];
        client.read_exact(&mut method_resp).await.unwrap();
        assert_eq!(method_resp, [0x05, 0x00]);

        let domain = b"example.com";
        let mut req = vec![0x05, 0x01, 0x00, 0x03, domain.len() as u8];
        req.extend_from_slice(domain);
        req.extend_from_slice(&443u16.to_be_bytes());
        client.write_all(&req).await.unwrap();

        let target = srv.await.unwrap().unwrap();
        assert_eq!(
            target,
            Socks5Target {
                host: "example.com".into(),
                port: 443
            }
        );

        // IPv4 request: 127.0.0.1:8080
        let (mut c2, mut s2) = duplex(256);
        let srv2 = tokio::spawn(async move { handshake_socks5(&mut s2).await });
        c2.write_all(&[0x05, 0x01, 0x00]).await.unwrap();
        let mut r2 = [0u8; 2];
        c2.read_exact(&mut r2).await.unwrap();
        c2.write_all(&[0x05, 0x01, 0x00, 0x01, 127, 0, 0, 1, 0x1F, 0x90])
            .await
            .unwrap();
        let t2 = srv2.await.unwrap().unwrap();
        assert_eq!(
            t2,
            Socks5Target {
                host: "127.0.0.1".into(),
                port: 8080
            }
        );
    }
}
