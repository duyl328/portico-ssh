use std::collections::HashSet;

use chrono::{DateTime, Utc};
use portico_protocol::NetworkThroughput;

/// Parses cross-OS `---PORTICO:NET---` section (Linux `/proc/net/dev`, macOS `netstat -ibn`,
/// Windows `Get-NetAdapterStatistics`) and computes live RX/TX bytes-per-second delta against
/// the daemon's cached prior counter `(rx_bytes, tx_bytes, sampled_at)`.
pub fn parse_network_section(
    section: &str,
    prev: Option<(u64, u64, DateTime<Utc>)>,
    now: DateTime<Utc>,
) -> (Option<NetworkThroughput>, Option<(u64, u64, DateTime<Utc>)>) {
    parse_network_section_with_pre(None, section, prev, now)
}

/// Same as `parse_network_section`, with an optional in-script `---PORTICO:NET_PRE---` baseline
/// so even the very first probe after startup immediately yields real-time RX/TX rates.
pub fn parse_network_section_with_pre(
    pre_section: Option<&str>,
    section: &str,
    prev: Option<(u64, u64, DateTime<Utc>)>,
    now: DateTime<Utc>,
) -> (Option<NetworkThroughput>, Option<(u64, u64, DateTime<Utc>)>) {
    let Some((rx_total, tx_total, post_ts_ms)) = parse_net_sample(section) else {
        return (None, prev);
    };

    // Prefer the daemon's multi-second cached delta when available (smoothest reading);
    // fall back to the in-script NET_PRE -> NET window on first probe or after counter reset.
    let (mut rx_rate, mut tx_rate) = if let Some((prev_rx, prev_tx, prev_ts)) = prev {
        let dt_ms = now.signed_duration_since(prev_ts).num_milliseconds();
        if dt_ms >= 250 && rx_total >= prev_rx && tx_total >= prev_tx {
            let dt_secs = dt_ms as f64 / 1000.0;
            (
                Some((rx_total - prev_rx) as f64 / dt_secs),
                Some((tx_total - prev_tx) as f64 / dt_secs),
            )
        } else {
            (None, None)
        }
    } else {
        (None, None)
    };

    if rx_rate.is_none() || tx_rate.is_none() {
        if let (Some(pre_str), Some(end_ms)) = (pre_section, post_ts_ms) {
            if let Some((pre_rx, pre_tx, Some(start_ms))) = parse_net_sample(pre_str) {
                let dt_ms = end_ms.saturating_sub(start_ms);
                if dt_ms >= 40 && rx_total >= pre_rx && tx_total >= pre_tx {
                    let dt_secs = dt_ms as f64 / 1000.0;
                    rx_rate = Some((rx_total - pre_rx) as f64 / dt_secs);
                    tx_rate = Some((tx_total - pre_tx) as f64 / dt_secs);
                }
            }
        }
    }

    (
        Some(NetworkThroughput {
            rx_bytes_per_sec: rx_rate,
            tx_bytes_per_sec: tx_rate,
            rx_bytes_total: rx_total,
            tx_bytes_total: tx_total,
        }),
        Some((rx_total, tx_total, now)),
    )
}

fn parse_net_sample(section: &str) -> Option<(u64, u64, Option<u64>)> {
    let mut tool = "";
    let mut ts_ms: Option<u64> = None;
    let mut body_lines = Vec::new();
    for line in section.lines() {
        let trimmed = line.trim();
        if trimmed.is_empty() {
            continue;
        }
        if let Some(t) = trimmed.strip_prefix("NET_TOOL=") {
            tool = t.trim();
            continue;
        }
        if let Some(raw_ms) = trimmed.strip_prefix("NET_TS_MS=") {
            if let Ok(v) = raw_ms.trim().parse::<u64>() {
                ts_ms = Some(v);
            }
            continue;
        }
        if let Some(raw_up) = trimmed.strip_prefix("NET_UPTIME=") {
            if let Some(first) = raw_up.split_whitespace().next() {
                if let Ok(secs) = first.parse::<f64>() {
                    if secs >= 0.0 {
                        ts_ms = Some((secs * 1000.0).round() as u64);
                    }
                }
            }
            continue;
        }
        body_lines.push(trimmed);
    }

    let totals = match tool {
        "proc" => parse_linux_proc_net_dev(&body_lines),
        "darwin_netstat" => parse_darwin_netstat(&body_lines),
        "win_net" => parse_windows_net_stats(&body_lines),
        _ => None,
    };

    totals.map(|(rx, tx)| (rx, tx, ts_ms))
}

fn is_ignored_linux_iface(iface: &str) -> bool {
    let base = iface.split('@').next().unwrap_or(iface);
    base == "lo"
        || base.starts_with("docker")
        || base.starts_with("veth")
        || base.starts_with("br-")
        || base.starts_with("virbr")
        || base.starts_with("cni")
        || base.starts_with("flannel")
        || base.starts_with("kube")
        || base.starts_with("podman")
        || base.starts_with("cali")
}

fn parse_linux_proc_net_dev(lines: &[&str]) -> Option<(u64, u64)> {
    let mut rx_sum = 0u64;
    let mut tx_sum = 0u64;
    let mut matched = false;

    for line in lines {
        let Some((raw_iface, rest)) = line.split_once(':') else {
            continue;
        };
        let iface = raw_iface.trim();
        if iface.is_empty() || is_ignored_linux_iface(iface) {
            continue;
        }
        let cols: Vec<&str> = rest.split_whitespace().collect();
        if cols.len() < 9 {
            continue;
        }
        let Ok(rx) = cols[0].parse::<u64>() else {
            continue;
        };
        let Ok(tx) = cols[8].parse::<u64>() else {
            continue;
        };
        rx_sum = rx_sum.saturating_add(rx);
        tx_sum = tx_sum.saturating_add(tx);
        matched = true;
    }

    matched.then_some((rx_sum, tx_sum))
}

fn is_ignored_darwin_iface(iface: &str) -> bool {
    iface.starts_with("lo")
        || iface.starts_with("gif")
        || iface.starts_with("stf")
        || iface.starts_with("anpi")
        || iface.starts_with("awdl")
        || iface.starts_with("llw")
        || iface.starts_with("bridge")
        || iface.starts_with("ap")
}

fn parse_darwin_netstat(lines: &[&str]) -> Option<(u64, u64)> {
    let mut ibytes_idx: Option<usize> = None;
    let mut obytes_idx: Option<usize> = None;
    let mut seen_ifaces: HashSet<String> = HashSet::new();
    let mut rx_sum = 0u64;
    let mut tx_sum = 0u64;
    let mut matched = false;

    for line in lines {
        let cols: Vec<&str> = line.split_whitespace().collect();
        if cols.first().copied() == Some("Name") {
            ibytes_idx = cols.iter().position(|c| *c == "Ibytes");
            obytes_idx = cols.iter().position(|c| *c == "Obytes");
            continue;
        }
        let (Some(i_idx), Some(o_idx)) = (ibytes_idx, obytes_idx) else {
            continue;
        };
        // Match link-layer summary rows (`<Link#...>`) so each interface is counted exactly once.
        if !line.contains("<Link#") {
            continue;
        }
        let iface = cols[0].trim_end_matches('*');
        if iface.is_empty() || is_ignored_darwin_iface(iface) || !seen_ifaces.insert(iface.to_string()) {
            continue;
        }
        // On rows without a MAC address column, columns shift left by 1 relative to the header.
        let shift = if cols.get(3).map(|s| s.contains(':') || s.contains('.')).unwrap_or(false) {
            0
        } else {
            1
        };
        let eff_i = i_idx.saturating_sub(shift);
        let eff_o = o_idx.saturating_sub(shift);
        let (Some(rx_s), Some(tx_s)) = (cols.get(eff_i), cols.get(eff_o)) else {
            continue;
        };
        let (Ok(rx), Ok(tx)) = (rx_s.parse::<u64>(), tx_s.parse::<u64>()) else {
            continue;
        };
        rx_sum = rx_sum.saturating_add(rx);
        tx_sum = tx_sum.saturating_add(tx);
        matched = true;
    }

    matched.then_some((rx_sum, tx_sum))
}

fn parse_windows_net_stats(lines: &[&str]) -> Option<(u64, u64)> {
    for line in lines {
        if let Some((rx_s, tx_s)) = line.split_once('|') {
            if let (Ok(rx), Ok(tx)) = (rx_s.trim().parse::<u64>(), tx_s.trim().parse::<u64>()) {
                return Some((rx, tx));
            }
        }
    }
    None
}

#[cfg(test)]
mod tests {
    use chrono::Duration as ChronoDuration;

    use super::*;

    #[test]
    fn parses_linux_proc_net_dev_filters_virtual_and_computes_rate() {
        let s1 = "\
NET_TOOL=proc
Inter-|   Receive                                                |  Transmit
 face |bytes    packets errs drop fifo frame compressed multicast|bytes    packets errs drop fifo colls carrier compressed
    lo: 99999999   100    0    0    0     0          0         0 99999999   100    0    0    0     0       0          0
  eth0: 1000000    100    0    0    0     0          0         0  200000    50    0    0    0     0       0          0
docker0: 500000     10    0    0    0     0          0         0  500000    10    0    0    0     0       0          0
veth9a1: 500000     10    0    0    0     0          0         0  500000    10    0    0    0     0       0          0
";
        let t1 = Utc::now();
        let (net1, sample1) = parse_network_section(s1, None, t1);
        let n1 = net1.unwrap();
        assert_eq!(n1.rx_bytes_total, 1_000_000);
        assert_eq!(n1.tx_bytes_total, 200_000);
        assert!(n1.rx_bytes_per_sec.is_none());

        let s2 = "\
NET_TOOL=proc
  eth0: 3000000    300    0    0    0     0          0         0  600000    90    0    0    0     0       0          0
";
        let t2 = t1 + ChronoDuration::seconds(4);
        let (net2, _) = parse_network_section(s2, sample1, t2);
        let n2 = net2.unwrap();
        assert!((n2.rx_bytes_per_sec.unwrap() - 500_000.0).abs() < 1.0);
        assert!((n2.tx_bytes_per_sec.unwrap() - 100_000.0).abs() < 1.0);
    }

    #[test]
    fn parses_darwin_and_windows_net_sections() {
        let mac = "\
NET_TOOL=darwin_netstat
Name       Mtu   Network       Address            Ipkts Ierrs     Ibytes    Opkts Oerrs     Obytes  Coll
lo0        16384 <Link#1>                        100000     0   99999999   100000     0   99999999     0
en0        1500  <Link#11>     aa:bb:cc:dd:ee:ff  20000     0    4000000    10000     0    1000000     0
en0        1500  192.168.1     192.168.1.5        20000     0    4000000    10000     0    1000000     0
";
        let t = Utc::now();
        let (mnet, _) = parse_network_section(mac, None, t);
        let m = mnet.unwrap();
        assert_eq!(m.rx_bytes_total, 4_000_000);
        assert_eq!(m.tx_bytes_total, 1_000_000);

        let win = "NET_TOOL=win_net\n8000000|2000000\n";
        let (wnet, _) = parse_network_section(win, Some((4_000_000, 1_000_000, t - ChronoDuration::seconds(2))), t);
        let w = wnet.unwrap();
        assert!((w.rx_bytes_per_sec.unwrap() - 2_000_000.0).abs() < 1.0);
        assert!((w.tx_bytes_per_sec.unwrap() - 500_000.0).abs() < 1.0);
    }

    #[test]
    fn computes_first_probe_rate_from_in_script_pre_and_post_samples() {
        let pre = "\
NET_UPTIME=12345.00 98765.00
NET_TOOL=proc
  eth0: 1000000    100    0    0    0     0          0         0  200000    50    0    0    0     0       0          0
";
        let post = "\
NET_UPTIME=12345.25 98765.50
NET_TOOL=proc
  eth0: 1100000    120    0    0    0     0          0         0  225000    60    0    0    0     0       0          0
";
        let (net, _) = parse_network_section_with_pre(Some(pre), post, None, Utc::now());
        let n = net.unwrap();
        assert!((n.rx_bytes_per_sec.unwrap() - 400_000.0).abs() < 1.0);
        assert!((n.tx_bytes_per_sec.unwrap() - 100_000.0).abs() < 1.0);

        let win_pre = "NET_TOOL=win_net\nNET_TS_MS=1700000000000\n5000000|1000000\n";
        let win_post = "NET_TOOL=win_net\nNET_TS_MS=1700000000500\n5250000|1050000\n";
        let (wnet, _) = parse_network_section_with_pre(Some(win_pre), win_post, None, Utc::now());
        let w = wnet.unwrap();
        assert!((w.rx_bytes_per_sec.unwrap() - 500_000.0).abs() < 1.0);
        assert!((w.tx_bytes_per_sec.unwrap() - 100_000.0).abs() < 1.0);
    }
}
