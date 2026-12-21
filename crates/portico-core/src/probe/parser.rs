use std::collections::HashMap;

use chrono::Utc;
use portico_protocol::{
    ContainerSummary, DiskUsage, GpuUsage, HostId, HostSnapshot, SystemInfo, UsageBytes,
};

pub fn parse_probe_output(host_id: HostId, raw: &str) -> HostSnapshot {
    parse_probe_output_with_state(host_id, raw, None, None, None, true).0
}

/// Parses probe output while optionally merging cached static `SystemInfo`, computing 0ms CPU%
/// delta against a previously cached `/proc/stat` counter, and retaining prior Docker stats when
/// `docker stats --no-stream` was skipped on fast host refreshes.
pub fn parse_probe_output_with_state(
    host_id: HostId,
    raw: &str,
    prev_cpu: Option<(u64, u64)>,
    cached_sys: Option<&SystemInfo>,
    prev_containers: Option<&[ContainerSummary]>,
    collected_docker_stats: bool,
) -> (HostSnapshot, Option<(u64, u64)>) {
    parse_probe_output_with_net(
        host_id,
        raw,
        prev_cpu,
        None,
        cached_sys,
        prev_containers,
        collected_docker_stats,
    )
}

/// Same as `parse_probe_output_with_state`, plus 0ms network RX/TX rate delta against prior probe.
pub fn parse_probe_output_with_net(
    host_id: HostId,
    raw: &str,
    prev_cpu: Option<(u64, u64)>,
    prev_net: Option<(u64, u64, chrono::DateTime<Utc>)>,
    cached_sys: Option<&SystemInfo>,
    prev_containers: Option<&[ContainerSummary]>,
    collected_docker_stats: bool,
) -> (HostSnapshot, Option<(u64, u64)>) {
    let sections = split_sections(raw);

    let parsed_sys = sections.get("SYS").and_then(|s| parse_sys_info(s));
    let mut system_info = match (cached_sys, parsed_sys) {
        (Some(cached), Some(fresh)) => {
            let mut merged = cached.clone();
            if fresh.os_name.is_some() {
                merged.os_name = fresh.os_name;
            }
            if fresh.kernel.is_some() {
                merged.kernel = fresh.kernel;
            }
            if fresh.arch.is_some() {
                merged.arch = fresh.arch;
            }
            if fresh.cpu_model.is_some() {
                merged.cpu_model = fresh.cpu_model;
            }
            if fresh.cpu_cores.is_some() {
                merged.cpu_cores = fresh.cpu_cores;
            }
            if fresh.board_model.is_some() {
                merged.board_model = fresh.board_model;
            }
            if fresh.uptime_secs.is_some() {
                merged.uptime_secs = fresh.uptime_secs;
            }
            Some(merged)
        }
        (Some(cached), None) => Some(cached.clone()),
        (None, fresh) => fresh,
    };

    if let Some(mem_spec) = sections.get("MEM_HW").and_then(|s| parse_mem_hw(s)) {
        system_info
            .get_or_insert_with(SystemInfo::default)
            .memory_spec = Some(mem_spec);
    }

    let (cpu_percent, latest_cpu_sample) = sections
        .get("CPU")
        .map(|s| parse_cpu_stat_with_prev(s, prev_cpu))
        .unwrap_or((None, prev_cpu));
    let memory = sections.get("MEM").and_then(|s| parse_meminfo(s));
    let disks = sections
        .get("DISK")
        .map(|s| parse_df(s))
        .unwrap_or_default();

    let mut gpus = Vec::new();
    if let Some(nv) = sections.get("NVIDIA") {
        gpus.extend(parse_nvidia_smi(nv));
    }
    if gpus.is_empty() {
        if let Some(jetson) = sections.get("JETSON") {
            gpus.extend(parse_jetson_gpu(jetson));
        }
    }

    let (mut containers, docker_error) = parse_docker(
        sections.get("DOCKER_PS").map(String::as_str).unwrap_or(""),
        sections.get("DOCKER_STATS").map(String::as_str).unwrap_or(""),
        sections.get("DOCKER_INFO").map(String::as_str).unwrap_or(""),
    );

    if !collected_docker_stats {
        if let Some(prev_list) = prev_containers {
            let prev_by_id: HashMap<&str, &ContainerSummary> =
                prev_list.iter().map(|c| (c.id.as_str(), c)).collect();
            for c in &mut containers {
                if c.state == "running" {
                    if let Some(prev) = prev_by_id.get(c.id.as_str()) {
                        if c.cpu_percent.is_none() {
                            c.cpu_percent = prev.cpu_percent;
                        }
                        if c.memory_used_bytes.is_none() {
                            c.memory_used_bytes = prev.memory_used_bytes;
                        }
                        if c.memory_limit_bytes.is_none() {
                            c.memory_limit_bytes = prev.memory_limit_bytes;
                        }
                        if c.memory_percent.is_none() {
                            c.memory_percent = prev.memory_percent;
                        }
                        if c.net_io.is_none() {
                            c.net_io = prev.net_io.clone();
                        }
                        if c.block_io.is_none() {
                            c.block_io = prev.block_io.clone();
                        }
                    }
                }
            }
        }
    }

    let now = Utc::now();
    let pre_net = sections.get("NET_PRE").map(String::as_str);
    let network = sections
        .get("NET")
        .and_then(|s| crate::probe::net::parse_network_section_with_pre(pre_net, s, prev_net, now).0);

    (
        HostSnapshot {
            host_id,
            reachable: true,
            active_endpoint: None,
            system_info,
            cpu_percent,
            memory,
            disks,
            gpus,
            network,
            containers,
            docker_error,
            error: None,
            auth_guidance: None,
            auto_bound_label: None,
            sampled_at: now,
        },
        latest_cpu_sample,
    )
}

fn parse_sys_info(section: &str) -> Option<SystemInfo> {
    let mut info = SystemInfo::default();
    let mut boot_sec: Option<u64> = None;
    let mut now_sec: Option<u64> = None;
    for line in section.lines() {
        let trimmed = line.trim();
        if trimmed.is_empty() {
            continue;
        }
        if let Some(rest) = trimmed.strip_prefix("PRETTY_NAME=") {
            let cleaned = rest.trim().trim_matches('"').trim_matches('\'').to_string();
            if !cleaned.is_empty() {
                info.os_name = Some(cleaned);
            }
        } else if let Some(rest) = trimmed.strip_prefix("PORTICO_UNAME=") {
            let mut parts = rest.split_whitespace();
            if let Some(krn) = parts.next() {
                if !krn.is_empty() {
                    info.kernel = Some(krn.to_string());
                }
            }
            if let Some(arch) = parts.next() {
                if !arch.is_empty() {
                    info.arch = Some(arch.to_string());
                }
            }
        } else if let Some(rest) = trimmed.strip_prefix("PORTICO_CORES=") {
            if let Ok(n) = rest.trim().parse::<u32>() {
                if n > 0 {
                    info.cpu_cores = Some(n);
                }
            }
        } else if let Some(rest) = trimmed.strip_prefix("PORTICO_BOARD=") {
            let cleaned = rest
                .trim()
                .replace("Technology Co., Ltd.", "")
                .split_whitespace()
                .collect::<Vec<_>>()
                .join(" ");
            let lower = cleaned.to_ascii_lowercase();
            if !cleaned.is_empty()
                && !lower.contains("to be filled")
                && !lower.contains("default string")
                && lower != "unknown"
            {
                info.board_model = Some(cleaned);
            }
        } else if let Some(rest) = trimmed.strip_prefix("PORTICO_UPTIME=") {
            if let Some(first) = rest.split_whitespace().next() {
                if let Ok(secs_f) = first.parse::<f64>() {
                    info.uptime_secs = Some(secs_f.max(0.0) as u64);
                }
            }
        } else if let Some(rest) = trimmed.strip_prefix("PORTICO_BOOT_RAW=") {
            // macOS `sysctl -n kern.boottime`: `{ sec = 1795955410, usec = 289353 } ...`
            if let Some(after_sec) = rest.split("sec =").nth(1) {
                let digits: String = after_sec
                    .trim()
                    .chars()
                    .take_while(|c| c.is_ascii_digit())
                    .collect();
                if let Ok(v) = digits.parse::<u64>() {
                    boot_sec = Some(v);
                }
            }
        } else if let Some(rest) = trimmed.strip_prefix("PORTICO_NOW=") {
            if let Ok(v) = rest.trim().parse::<u64>() {
                now_sec = Some(v);
            }
        } else if let Some((k, v)) = trimmed.split_once(':') {
            let kl = k.trim().to_ascii_lowercase();
            if (kl == "model name" || kl == "model" || kl == "hardware") && info.cpu_model.is_none() {
                let cleaned = v.trim().to_string();
                if !cleaned.is_empty() {
                    info.cpu_model = Some(cleaned);
                }
            }
        } else if info.os_name.is_none() && !trimmed.contains('=') {
            info.os_name = Some(trimmed.to_string());
        }
    }

    if info.uptime_secs.is_none() {
        if let (Some(b), Some(n)) = (boot_sec, now_sec) {
            if n >= b {
                info.uptime_secs = Some(n - b);
            }
        }
    }

    if info.os_name.is_none()
        && info.kernel.is_none()
        && info.arch.is_none()
        && info.cpu_model.is_none()
        && info.cpu_cores.is_none()
        && info.board_model.is_none()
        && info.uptime_secs.is_none()
    {
        None
    } else {
        Some(info)
    }
}

/// Parses rootless `udevadm info -q property -p /sys/devices/virtual/dmi/id` DIMM fields
/// into a concise human-readable summary such as:
/// `2×32G DDR5 4800 MT/s · Asgard VAM5US60C40BG-DHMRBN`
fn parse_mem_hw(section: &str) -> Option<String> {
    #[derive(Default)]
    struct Dimm {
        present: Option<bool>,
        size_bytes: Option<u64>,
        mem_type: Option<String>,
        speed_mts: Option<String>,
        configured_speed_mts: Option<String>,
        manufacturer: Option<String>,
        part_number: Option<String>,
    }

    let mut dimms: HashMap<u32, Dimm> = HashMap::new();
    for line in section.lines() {
        let Some((key, raw_val)) = line.trim().split_once('=') else {
            continue;
        };
        let Some(rest) = key.strip_prefix("MEMORY_DEVICE_") else {
            continue;
        };
        let Some((idx_str, field)) = rest.split_once('_') else {
            continue;
        };
        let Ok(idx) = idx_str.parse::<u32>() else {
            continue;
        };
        let val = raw_val.trim();
        let clean_opt = |s: &str| -> Option<String> {
            let t = s.trim();
            let l = t.to_ascii_lowercase();
            if t.is_empty()
                || l == "unknown"
                || l == "not specified"
                || l == "none"
                || l == "no dimm"
                || l.contains("to be filled")
            {
                None
            } else {
                Some(t.to_string())
            }
        };

        let entry = dimms.entry(idx).or_default();
        match field {
            "PRESENT" => entry.present = Some(val != "0"),
            "SIZE" => entry.size_bytes = val.parse::<u64>().ok(),
            "TYPE" => entry.mem_type = clean_opt(val),
            "SPEED_MTS" => entry.speed_mts = clean_opt(val),
            "CONFIGURED_SPEED_MTS" => entry.configured_speed_mts = clean_opt(val),
            "MANUFACTURER" => entry.manufacturer = clean_opt(val),
            "PART_NUMBER" => entry.part_number = clean_opt(val),
            _ => {}
        }
    }

    let mut indices: Vec<u32> = dimms.keys().copied().collect();
    indices.sort_unstable();

    let populated: Vec<&Dimm> = indices
        .iter()
        .filter_map(|i| dimms.get(i))
        .filter(|d| d.present != Some(false) && d.size_bytes.unwrap_or(0) > 0)
        .collect();

    if populated.is_empty() {
        return None;
    }

    let first = populated[0];
    let all_same_size = populated
        .iter()
        .all(|d| d.size_bytes == first.size_bytes);
    let size_part = if all_same_size {
        let gib = first.size_bytes.unwrap_or(0) / (1024 * 1024 * 1024);
        if populated.len() > 1 {
            format!("{}×{}G", populated.len(), gib)
        } else {
            format!("{gib}G")
        }
    } else {
        populated
            .iter()
            .map(|d| format!("{}G", d.size_bytes.unwrap_or(0) / (1024 * 1024 * 1024)))
            .collect::<Vec<_>>()
            .join("+")
    };

    let mut head = vec![size_part];
    if let Some(ref t) = first.mem_type {
        head.push(t.clone());
    }
    if let Some(speed) = first
        .configured_speed_mts
        .as_ref()
        .or(first.speed_mts.as_ref())
    {
        head.push(format!("{speed} MT/s"));
    }

    let mut brand_parts = Vec::new();
    if let Some(ref m) = first.manufacturer {
        brand_parts.push(m.clone());
    }
    if let Some(ref p) = first.part_number {
        brand_parts.push(p.clone());
    }

    if brand_parts.is_empty() {
        Some(head.join(" "))
    } else {
        Some(format!("{} · {}", head.join(" "), brand_parts.join(" ")))
    }
}

fn split_sections(raw: &str) -> HashMap<String, String> {
    let mut map: HashMap<String, String> = HashMap::new();
    let mut current: Option<String> = None;

    for line in raw.lines() {
        let trimmed = line.trim();
        if let Some(rest) = trimmed.strip_prefix("---PORTICO:") {
            if let Some(name) = rest.strip_suffix("---") {
                current = Some(name.to_string());
                map.entry(name.to_string()).or_default();
                continue;
            }
        }
        if let Some(ref key) = current {
            if let Some(buf) = map.get_mut(key) {
                if !buf.is_empty() {
                    buf.push('\n');
                }
                buf.push_str(line);
            }
        }
    }
    map
}

fn parse_cpu_stat_with_prev(
    section: &str,
    prev_sample: Option<(u64, u64)>,
) -> (Option<f32>, Option<(u64, u64)>) {
    let samples: Vec<(u64, u64)> = section
        .lines()
        .filter_map(|line| {
            let mut parts = line.split_whitespace();
            let head = parts.next()?;
            if head != "cpu" {
                return None;
            }
            let nums: Vec<u64> = parts.filter_map(|p| p.parse::<u64>().ok()).collect();
            if nums.len() < 4 {
                return None;
            }
            let idle = nums[3].saturating_add(nums.get(4).copied().unwrap_or(0));
            let total: u64 = nums.iter().copied().sum();
            Some((idle, total))
        })
        .collect();

    if samples.len() >= 2 {
        let (idle1, total1) = samples[0];
        let (idle2, total2) = samples[samples.len() - 1];
        let d_total = total2.saturating_sub(total1);
        let d_idle = idle2.saturating_sub(idle1);
        let pct = if d_total > 0 {
            let busy = d_total.saturating_sub(d_idle) as f64;
            Some(((busy / d_total as f64) * 100.0) as f32)
        } else {
            None
        };
        return (pct, Some((idle2, total2)));
    }

    if let Some(&(idle2, total2)) = samples.last() {
        let pct = prev_sample.and_then(|(idle1, total1)| {
            let d_total = total2.saturating_sub(total1);
            let d_idle = idle2.saturating_sub(idle1);
            if d_total > 0 {
                let busy = d_total.saturating_sub(d_idle) as f64;
                Some(((busy / d_total as f64) * 100.0) as f32)
            } else {
                None
            }
        });
        return (pct, Some((idle2, total2)));
    }

    // Direct percentage (e.g. Windows PowerShell `PORTICO_CPU_PCT=24`)
    for line in section.lines() {
        if let Some(rest) = line.trim().strip_prefix("PORTICO_CPU_PCT=") {
            if let Ok(pct) = rest.trim().parse::<f32>() {
                return (Some(pct.clamp(0.0, 100.0)), prev_sample);
            }
        }
    }

    // macOS `top -l 2 -n 0 -s 0`: `CPU usage: 2.77% user, 11.11% sys, 86.11% idle`
    for line in section.lines().rev() {
        let trimmed = line.trim();
        if let Some(rest) = trimmed.strip_prefix("CPU usage:") {
            for part in rest.split(',') {
                let p = part.trim();
                if p.ends_with("idle") {
                    let num = p
                        .split('%')
                        .next()
                        .unwrap_or("")
                        .trim()
                        .parse::<f32>()
                        .ok();
                    if let Some(idle) = num {
                        return (Some((100.0 - idle).clamp(0.0, 100.0)), prev_sample);
                    }
                }
            }
        }
    }
    (None, prev_sample)
}

fn parse_meminfo(section: &str) -> Option<UsageBytes> {
    let mut kv: HashMap<&str, u64> = HashMap::new();
    let mut darwin_total: Option<u64> = None;
    let mut darwin_page_size: u64 = 16384;
    let mut vm_pages: HashMap<&str, u64> = HashMap::new();

    for line in section.lines() {
        let trimmed = line.trim();
        if let Some(rest) = trimmed.strip_prefix("PORTICO_DARWIN_MEMTOTAL=") {
            darwin_total = rest.trim().parse::<u64>().ok();
            continue;
        }
        if trimmed.contains("page size of") {
            if let Some(after) = trimmed.split("page size of").nth(1) {
                if let Some(sz) = after.split_whitespace().next().and_then(|s| s.parse::<u64>().ok()) {
                    darwin_page_size = sz;
                }
            }
            continue;
        }
        if let Some((key, rest)) = trimmed.split_once(':') {
            let k = key.trim();
            if let Some(val_str) = rest.split_whitespace().next() {
                if let Ok(num) = val_str.trim_end_matches('.').parse::<u64>() {
                    kv.insert(k, num * 1024);
                    vm_pages.insert(k, num);
                }
            }
        }
    }

    if let Some(total) = kv.get("MemTotal").copied() {
        let available = kv.get("MemAvailable").copied().unwrap_or_else(|| {
            kv.get("MemFree").copied().unwrap_or(0)
                + kv.get("Buffers").copied().unwrap_or(0)
                + kv.get("Cached").copied().unwrap_or(0)
        });
        let used = total.saturating_sub(available);
        return Some(UsageBytes {
            used_bytes: used,
            total_bytes: total,
        });
    }

    // macOS `vm_stat` Activity Monitor parity:
    // Used = App Memory (Anonymous - Purgeable) + Wired + Occupied by Compressor.
    let total = darwin_total?;
    let wired = vm_pages.get("Pages wired down").copied().unwrap_or(0);
    let compressed = vm_pages
        .get("Pages occupied by compressor")
        .copied()
        .unwrap_or(0);
    let app_pages = if let Some(&anon) = vm_pages.get("Anonymous pages") {
        let purgeable = vm_pages.get("Pages purgeable").copied().unwrap_or(0);
        anon.saturating_sub(purgeable)
    } else {
        vm_pages.get("Pages active").copied().unwrap_or(0)
    };
    let used = app_pages
        .saturating_add(wired)
        .saturating_add(compressed)
        .saturating_mul(darwin_page_size)
        .min(total);
    Some(UsageBytes {
        used_bytes: used,
        total_bytes: total,
    })
}

fn parse_df(section: &str) -> Vec<DiskUsage> {
    let mut lines = section.lines();
    let Some(header) = lines.next() else {
        return Vec::new();
    };
    let is_kib = header.contains("1024-blocks") || header.contains("1K-blocks");
    let multiplier: u64 = if is_kib { 1024 } else { 1 };

    let mut out = Vec::new();
    let mut seen_mounts = std::collections::HashSet::new();
    let mut apfs_data_volume: Option<(u64, u64)> = None;
    let mut openwrt_root_overlay_total: Option<u64> = None;

    for line in lines {
        let cols: Vec<&str> = line.split_whitespace().collect();
        if cols.len() < 6 {
            continue;
        }
        let fs = cols[0];
        let mount = cols[5..].join(" ");
        let Ok(total_raw) = cols[1].parse::<u64>() else {
            continue;
        };
        let Ok(used_raw) = cols[2].parse::<u64>() else {
            continue;
        };
        let avail_raw = cols[3].parse::<u64>().ok();
        if total_raw == 0 {
            continue;
        }

        // On macOS APFS, `/System/Volumes/Data` shares the container with `/` and reflects
        // real user + OS disk occupancy via `total - available`.
        if mount == "/System/Volumes/Data" {
            let total_bytes = total_raw.saturating_mul(multiplier);
            let used_bytes = avail_raw
                .map(|a| total_raw.saturating_sub(a).saturating_mul(multiplier))
                .unwrap_or_else(|| used_raw.saturating_mul(multiplier));
            apfs_data_volume = Some((used_bytes, total_bytes));
            continue;
        }

        if should_skip_filesystem(fs, &mount) || !seen_mounts.insert(mount.clone()) {
            continue;
        }

        let total_bytes = total_raw.saturating_mul(multiplier);
        if fs == "overlayfs:/overlay" && mount == "/" {
            openwrt_root_overlay_total = Some(total_bytes);
        }

        out.push(DiskUsage {
            mount_point: mount,
            used_bytes: used_raw.saturating_mul(multiplier),
            total_bytes,
        });
    }

    // On OpenWrt, `overlayfs:/overlay` (`/`) and its backing device (`/overlay`) report the exact
    // same writable partition; keep `/` and drop the duplicate `/overlay` entry.
    if let Some(root_total) = openwrt_root_overlay_total {
        out.retain(|d| !(d.mount_point == "/overlay" && d.total_bytes == root_total));
    }

    if let Some((used_bytes, total_bytes)) = apfs_data_volume {
        if let Some(root) = out.iter_mut().find(|d| d.mount_point == "/") {
            root.used_bytes = used_bytes;
            root.total_bytes = total_bytes;
        } else {
            out.insert(
                0,
                DiskUsage {
                    mount_point: "/".to_string(),
                    used_bytes,
                    total_bytes,
                },
            );
        }
    }
    out
}

fn should_skip_filesystem(fs: &str, mount: &str) -> bool {
    // OpenWrt mounts its writable root filesystem as `overlayfs:/overlay` on `/`.
    if fs == "overlayfs:/overlay" && mount == "/" {
        return false;
    }
    let skip_fs = [
        "tmpfs", "devtmpfs", "devfs", "overlay", "udev", "squashfs", "shm", "map",
    ];
    if skip_fs.iter().any(|s| fs == *s || fs.starts_with(s)) {
        return true;
    }
    mount == "/rom"
        || mount.starts_with("/rom/")
        || mount.starts_with("/snap")
        || mount.starts_with("/sys")
        || mount.starts_with("/proc")
        || mount.starts_with("/dev")
        || mount.starts_with("/System/Volumes/")
        || mount == "/boot/efi"
        || mount.starts_with("/boot/efi/")
        || (mount.starts_with("/run") && !mount.starts_with("/run/media"))
        || mount.contains("/docker/overlay2")
}

fn parse_nvidia_smi(section: &str) -> Vec<GpuUsage> {
    section
        .lines()
        .filter_map(|line| {
            let trimmed = line.trim();
            if trimmed.is_empty() {
                return None;
            }
            let cols: Vec<&str> = trimmed.split(',').map(str::trim).collect();
            if cols.len() < 5 {
                return None;
            }
            Some(GpuUsage {
                name: cols[0].to_string(),
                utilization_percent: cols[1].parse::<f32>().ok(),
                memory_used_mb: cols[2].parse::<u64>().ok(),
                memory_total_mb: cols[3].parse::<u64>().ok(),
                temperature_celsius: cols[4].parse::<f32>().ok(),
            })
        })
        .collect()
}

fn parse_jetson_gpu(section: &str) -> Vec<GpuUsage> {
    section
        .lines()
        .filter_map(|line| {
            let trimmed = line.trim();
            if trimmed.is_empty() {
                return None;
            }
            let cols: Vec<&str> = trimmed.split('|').collect();
            if cols.len() < 3 {
                return None;
            }
            let name = if cols[0].trim().is_empty() {
                "Jetson GPU".to_string()
            } else {
                cols[0].trim().to_string()
            };
            // Jetson `/sys/devices/gpu.0/load` reports load in tenths of a percent (0..1000).
            let util = cols[1].trim().parse::<f32>().ok().map(|v| (v / 10.0).min(100.0));
            // Linux thermal_zone temp is in millidegrees Celsius.
            let temp = cols[2].trim().parse::<f32>().ok().map(|v| {
                if v > 200.0 {
                    v / 1000.0
                } else {
                    v
                }
            });
            Some(GpuUsage {
                name,
                utilization_percent: util,
                memory_used_mb: None,
                memory_total_mb: None,
                temperature_celsius: temp,
            })
        })
        .collect()
}

#[derive(Default, Clone)]
struct ParsedDockerStats {
    cpu_percent: Option<f32>,
    memory_used_bytes: Option<u64>,
    memory_limit_bytes: Option<u64>,
    memory_percent: Option<f32>,
    net_io: Option<String>,
    block_io: Option<String>,
}

fn parse_docker(
    ps_section: &str,
    stats_section: &str,
    info_section: &str,
) -> (Vec<ContainerSummary>, Option<String>) {
    let mut stats_map: HashMap<String, ParsedDockerStats> = HashMap::new();
    for line in stats_section.lines() {
        let cols: Vec<&str> = line.split('\t').collect();
        if cols.len() < 3 {
            continue;
        }
        let id = cols[0].trim();
        let cpu = cols[1].trim().trim_end_matches('%').parse::<f32>().ok();
        let mut mem_parts = cols[2].split('/');
        let mem_used = mem_parts.next().and_then(|s| parse_human_bytes(s.trim()));
        let mem_limit = mem_parts.next().and_then(|s| parse_human_bytes(s.trim()));
        let mem_pct = cols
            .get(3)
            .and_then(|s| s.trim().trim_end_matches('%').parse::<f32>().ok())
            .or_else(|| match (mem_used, mem_limit) {
                (Some(u), Some(l)) if l > 0 => Some(((u as f64 / l as f64) * 100.0) as f32),
                _ => None,
            });
        let net_io = cols
            .get(4)
            .map(|s| s.trim().to_string())
            .filter(|s| !s.is_empty() && s != "-- / --");
        let block_io = cols
            .get(5)
            .map(|s| s.trim().to_string())
            .filter(|s| !s.is_empty() && s != "-- / --");
        stats_map.insert(
            id.to_string(),
            ParsedDockerStats {
                cpu_percent: cpu,
                memory_used_bytes: mem_used,
                memory_limit_bytes: mem_limit,
                memory_percent: mem_pct,
                net_io,
                block_io,
            },
        );
    }

    let mut containers = Vec::new();
    let mut error_line: Option<String> = None;

    for line in ps_section.lines() {
        let trimmed = line.trim();
        if trimmed.is_empty() {
            continue;
        }
        let cols: Vec<&str> = trimmed.split('\t').collect();
        if cols.len() < 5 {
            if error_line.is_none() {
                error_line = Some(trimmed.to_string());
            }
            continue;
        }
        let id = cols[0].trim().to_string();
        let ports = cols
            .get(5)
            .map(|s| s.trim().to_string())
            .filter(|s| !s.is_empty());
        let st = stats_map
            .iter()
            .find(|(k, _)| id.starts_with(k.as_str()) || k.starts_with(id.as_str()))
            .map(|(_, v)| v.clone())
            .unwrap_or_default();
        containers.push(ContainerSummary {
            id,
            name: cols[1].trim().to_string(),
            image: cols[2].trim().to_string(),
            state: cols[3].trim().to_string(),
            status: cols[4].trim().to_string(),
            ports,
            cpu_percent: st.cpu_percent,
            memory_used_bytes: st.memory_used_bytes,
            memory_limit_bytes: st.memory_limit_bytes,
            memory_percent: st.memory_percent,
            net_io: st.net_io,
            block_io: st.block_io,
        });
    }

    if !containers.is_empty() {
        return (containers, None);
    }

    // Build rich diagnostic covering both Docker Server (Engine) and Docker Desktop.
    let mut info: HashMap<&str, &str> = HashMap::new();
    for line in info_section.lines() {
        if let Some((k, v)) = line.split_once('=') {
            let v = v.trim();
            if !v.is_empty() {
                info.insert(k.trim(), v);
            }
        }
    }

    let has_engine = info.contains_key("ENGINE_BIN")
        || info.contains_key("ENGINE_UNIT")
        || info.contains_key("ENGINE_SOCK")
        || info.contains_key("ROOTLESS_SOCK");
    let engine_active = info.get("ENGINE_SVC").copied() == Some("active")
        || info.contains_key("ENGINE_SOCK")
        || info.contains_key("ROOTLESS_SOCK");
    let has_desktop = info.contains_key("DESKTOP_DIR") || info.contains_key("DESKTOP_SOCK");
    let desktop_active = info.contains_key("DESKTOP_SOCK");
    let has_cli = info.contains_key("CLI");

    let docker_error = if let Some(ref raw_err) = error_line {
        let lower = raw_err.to_ascii_lowercase();
        let perm_denied = lower.contains("permission denied");
        let mut parts: Vec<String> = Vec::new();
        if has_engine {
            if engine_active && perm_denied {
                parts.push("Docker Server 已运行但无权限访问 docker.sock".into());
            } else if engine_active {
                parts.push("Docker Server 运行中".into());
            } else {
                parts.push("Docker Server 未启动".into());
            }
        }
        if has_desktop {
            if desktop_active && perm_denied {
                parts.push("Docker Desktop 已运行但无权限".into());
            } else if desktop_active {
                parts.push("Docker Desktop 运行中".into());
            } else {
                parts.push("Docker Desktop 未启动".into());
            }
        }
        if !parts.is_empty() {
            Some(format!("{} | {}", parts.join(" · "), raw_err))
        } else {
            Some(raw_err.clone())
        }
    } else if !has_cli && (has_engine || has_desktop) {
        let mut parts: Vec<&str> = Vec::new();
        if has_engine {
            parts.push(if engine_active { "Docker Server 运行中" } else { "Docker Server 未启动" });
        }
        if has_desktop {
            parts.push(if desktop_active { "Docker Desktop 运行中" } else { "Docker Desktop 未启动" });
        }
        Some(parts.join(" · "))
    } else if has_cli && !engine_active && !desktop_active && (has_engine || has_desktop) {
        let mut parts: Vec<&str> = Vec::new();
        if has_engine {
            parts.push("Docker Server 未启动");
        }
        if has_desktop {
            parts.push("Docker Desktop 未启动");
        }
        Some(parts.join(" · "))
    } else {
        None
    };

    (containers, docker_error)
}

fn parse_human_bytes(input: &str) -> Option<u64> {
    let s = input.trim();
    let idx = s
        .find(|c: char| !c.is_ascii_digit() && c != '.')
        .unwrap_or(s.len());
    let num: f64 = s[..idx].parse().ok()?;
    let unit = s[idx..].trim().to_ascii_lowercase();
    let mult = match unit.as_str() {
        "" | "b" => 1.0,
        "kb" | "k" => 1_000.0,
        "kib" => 1024.0,
        "mb" | "m" => 1_000_000.0,
        "mib" => 1024.0 * 1024.0,
        "gb" | "g" => 1_000_000_000.0,
        "gib" => 1024.0 * 1024.0 * 1024.0,
        "tb" | "t" => 1_000_000_000_000.0,
        "tib" => 1024.0 * 1024.0 * 1024.0 * 1024.0,
        _ => return None,
    };
    Some((num * mult) as u64)
}

#[cfg(test)]
mod tests {
    use uuid::Uuid;

    use super::*;

    #[test]
    fn parses_linux_jetson_and_docker_snapshot() {
        let sample = "\
---PORTICO:CPU---
cpu  1000 0 500 8500 0 0 0 0 0 0
cpu  1250 0 600 9150 0 0 0 0 0 0
---PORTICO:MEM---
MemTotal:        4096000 kB
MemFree:          512000 kB
MemAvailable:    1536000 kB
---PORTICO:DISK---
Filesystem     1B-blocks        Used   Available Use% Mounted on
/dev/mmcblk0p1 64000000000 48000000000 16000000000  75% /
tmpfs          2000000000    10000000  1990000000   1% /run
---PORTICO:NVIDIA---
---PORTICO:JETSON---
NVIDIA Jetson Nano Developer Kit|640|54500
---PORTICO:DOCKER_PS---
abc123def456\tnav2\tros:humble\trunning\tUp 3 hours
999888777666\tlidar\tunitree/lidar:v2\texited\tExited (1) 5 minutes ago
---PORTICO:DOCKER_STATS---
abc123def456\t24.50%\t312.5MiB / 3.9GiB
";
        let snap = parse_probe_output(Uuid::new_v4(), sample);
        assert!((snap.cpu_percent.unwrap() - 35.0).abs() < 0.2);
        let mem = snap.memory.unwrap();
        assert_eq!(mem.total_bytes, 4096000 * 1024);
        assert_eq!(mem.used_bytes, (4096000 - 1536000) * 1024);
        assert_eq!(snap.disks.len(), 1);
        assert_eq!(snap.disks[0].mount_point, "/");
        assert_eq!(snap.gpus.len(), 1);
        assert_eq!(snap.gpus[0].name, "NVIDIA Jetson Nano Developer Kit");
        assert!((snap.gpus[0].utilization_percent.unwrap() - 64.0).abs() < 0.1);
        assert!((snap.gpus[0].temperature_celsius.unwrap() - 54.5).abs() < 0.1);
        assert_eq!(snap.containers.len(), 2);
        assert_eq!(snap.containers[0].name, "nav2");
        assert!((snap.containers[0].cpu_percent.unwrap() - 24.5).abs() < 0.1);
        assert!(snap.containers[0].memory_used_bytes.unwrap() > 300 * 1024 * 1024);
        assert_eq!(snap.containers[1].state, "exited");
        assert!(snap.docker_error.is_none());
    }

    #[test]
    fn parses_system_info_and_stopped_docker_server_and_desktop() {
        let sample = "\
---PORTICO:SYS---
PRETTY_NAME=\"Ubuntu 26.04.1 LTS\"
PORTICO_UNAME=7.0.0-48-generic x86_64
model name\t: AMD Ryzen 9 9950X 16-Core Processor
PORTICO_CORES=32
PORTICO_BOARD=Gigabyte Technology Co., Ltd. X870 AORUS ELITE WIFI7
PORTICO_UPTIME=932223.12 1000.00
---PORTICO:MEM_HW---
MEMORY_DEVICE_0_PRESENT=0
MEMORY_DEVICE_1_SIZE=34359738368
MEMORY_DEVICE_1_TYPE=DDR5
MEMORY_DEVICE_1_SPEED_MTS=4800
MEMORY_DEVICE_1_MANUFACTURER=Asgard
MEMORY_DEVICE_1_PART_NUMBER=VAM5US60C40BG-DHMRBN
MEMORY_DEVICE_3_SIZE=34359738368
MEMORY_DEVICE_3_TYPE=DDR5
MEMORY_DEVICE_3_SPEED_MTS=4800
MEMORY_DEVICE_3_MANUFACTURER=Asgard
MEMORY_DEVICE_3_PART_NUMBER=VAM5US60C40BG-DHMRBN
---PORTICO:DOCKER_INFO---
CLI=/usr/local/bin/docker
ENGINE_BIN=/usr/bin/dockerd
ENGINE_SVC=inactive
ENGINE_UNIT=present
ENGINE_SOCK=
ROOTLESS_SOCK=
DESKTOP_DIR=present
DESKTOP_SOCK=
---PORTICO:DOCKER_PS---
failed to connect to the docker API at unix:///home/dev/.docker/desktop/docker.sock
";
        let snap = parse_probe_output(Uuid::new_v4(), sample);
        let sys = snap.system_info.unwrap();
        assert_eq!(sys.os_name.as_deref(), Some("Ubuntu 26.04.1 LTS"));
        assert_eq!(sys.arch.as_deref(), Some("x86_64"));
        assert_eq!(sys.cpu_cores, Some(32));
        assert_eq!(sys.board_model.as_deref(), Some("Gigabyte X870 AORUS ELITE WIFI7"));
        assert_eq!(
            sys.memory_spec.as_deref(),
            Some("2×32G DDR5 4800 MT/s · Asgard VAM5US60C40BG-DHMRBN")
        );
        assert!(snap.containers.is_empty());
        let err = snap.docker_error.unwrap();
        assert!(err.contains("Docker Server 未启动"));
        assert!(err.contains("Docker Desktop 未启动"));
    }

    #[test]
    fn parses_macos_darwin_probe_and_deduplicates_apfs_volumes() {
        let sample = "\
---PORTICO:SYS---
PRETTY_NAME=macOS 26.6.1
PORTICO_UNAME=25.6.0 arm64
model name: Apple M4
PORTICO_CORES=10
PORTICO_BOARD=Mac16,10
PORTICO_BOOT_RAW={ sec = 1795955410, usec = 289353 } Sun Nov 29 20:30:10 2026
PORTICO_NOW=1797758046
---PORTICO:CPU---
CPU usage: 2.77% user, 11.11% sys, 86.11% idle
---PORTICO:MEM---
PORTICO_DARWIN_MEMTOTAL=17179869184
Mach Virtual Memory Statistics: (page size of 16384 bytes)
Pages active:                                 391459.
Pages wired down:                             140826.
Pages purgeable:                               10284.
Anonymous pages:                              568227.
Pages occupied by compressor:                  73242.
---PORTICO:DISK---
Filesystem     1024-blocks       Used  Available Capacity  Mounted on
/dev/disk3s3s1   239362496   12341360   74731576    15%    /
devfs                  221        221          0   100%    /dev
/dev/disk3s6     239362496    5243160   74731576     7%    /System/Volumes/VM
/dev/disk3s4     239362496    8806460   74731576    11%    /System/Volumes/Preboot
/dev/disk3s1     239362496  136806420   74731576    65%    /System/Volumes/Data
map auto_home            0          0          0   100%    /System/Volumes/Data/home
/dev/disk13s1   1953309744  339223064 1613793872    18%    /Volumes/Data-1
/dev/disk12s1   1953309744 1619395072  333621864    83%    /Volumes/Data-2
";
        let snap = parse_probe_output(Uuid::new_v4(), sample);
        let sys = snap.system_info.unwrap();
        assert_eq!(sys.os_name.as_deref(), Some("macOS 26.6.1"));
        assert_eq!(sys.cpu_model.as_deref(), Some("Apple M4"));
        assert_eq!(sys.cpu_cores, Some(10));
        assert_eq!(sys.board_model.as_deref(), Some("Mac16,10"));
        assert_eq!(sys.uptime_secs, Some(1797758046 - 1795955410));

        assert!((snap.cpu_percent.unwrap() - 13.89).abs() < 0.05);

        let mem = snap.memory.unwrap();
        assert_eq!(mem.total_bytes, 17_179_869_184);
        assert_eq!(mem.used_bytes, (568_227 - 10_284 + 140_826 + 73_242) * 16_384);

        // APFS system volumes collapsed into single `/` + 2 real external drives = 3 disks.
        assert_eq!(snap.disks.len(), 3);
        assert_eq!(snap.disks[0].mount_point, "/");
        assert_eq!(snap.disks[0].total_bytes, 239_362_496 * 1024);
        assert_eq!(snap.disks[0].used_bytes, (239_362_496 - 74_731_576) * 1024);
        assert_eq!(snap.disks[1].mount_point, "/Volumes/Data-1");
        assert_eq!(snap.disks[2].mount_point, "/Volumes/Data-2");
    }

    #[test]
    fn computes_zero_sleep_cpu_delta_and_reuses_cached_sys_info() {
        let host_id = Uuid::new_v4();
        let cached_sys = SystemInfo {
            os_name: Some("OpenWrt 21.02".into()),
            cpu_model: Some("ARMv8".into()),
            uptime_secs: Some(100),
            ..Default::default()
        };
        let frame1 = "\
---PORTICO:SYS---
PORTICO_UPTIME=200.00 10.00
---PORTICO:CPU---
cpu  100 0 100 800 0 0 0 0
";
        let (snap1, sample1) = parse_probe_output_with_state(
            host_id,
            frame1,
            None,
            Some(&cached_sys),
            None,
            false,
        );
        assert!(snap1.cpu_percent.is_none());
        assert_eq!(sample1, Some((800, 1000)));
        assert_eq!(snap1.system_info.as_ref().unwrap().os_name.as_deref(), Some("OpenWrt 21.02"));
        assert_eq!(snap1.system_info.as_ref().unwrap().uptime_secs, Some(200));

        // Second single-line `/proc/stat` read (0ms remote sleep) computes exact 40% CPU busy delta.
        let frame2 = "\
---PORTICO:SYS---
PORTICO_UPTIME=205.00 10.00
---PORTICO:CPU---
cpu  130 0 110 860 0 0 0 0
";
        let (snap2, sample2) = parse_probe_output_with_state(
            host_id,
            frame2,
            sample1,
            snap1.system_info.as_ref(),
            None,
            false,
        );
        assert!((snap2.cpu_percent.unwrap() - 40.0).abs() < 0.1);
        assert_eq!(sample2, Some((860, 1100)));
        assert_eq!(snap2.system_info.as_ref().unwrap().uptime_secs, Some(205));
    }

    #[test]
    fn skips_openwrt_readonly_rom_and_reports_writable_overlay_root() {
        let sample = "\
---PORTICO:DISK---
Filesystem           1024-blocks      Used Available Capacity Mounted on
/dev/root                  77568     77568         0 100% /rom
tmpfs                     501640       784    500856   0% /tmp
/dev/loop0               6795648    452100   6343548   7% /overlay
overlayfs:/overlay       6795648    452100   6343548   7% /
tmpfs                        512         0       512   0% /dev
/dev/sda1               30000000   6000000  24000000  20% /mnt/usb
";
        let snap = parse_probe_output(Uuid::new_v4(), sample);
        assert_eq!(snap.disks.len(), 2);
        assert_eq!(snap.disks[0].mount_point, "/");
        assert_eq!(snap.disks[0].total_bytes, 6_795_648 * 1024);
        assert_eq!(snap.disks[0].used_bytes, 452_100 * 1024);
        assert_eq!(snap.disks[1].mount_point, "/mnt/usb");
    }

    #[test]
    fn parses_windows_probe_output_with_drives_and_gpu() {
        let raw = r#"
---PORTICO:SYS---
PRETTY_NAME=Microsoft Windows 11 Pro
PORTICO_UNAME=10.0.26200 AMD64
PORTICO_UPTIME=7200
model name: Intel(R) Core(TM) i9-14900K
PORTICO_CORES=32
---PORTICO:CPU---
PORTICO_CPU_PCT=18
---PORTICO:MEM---
MemTotal: 67108864 kB
MemAvailable: 41943040 kB
---PORTICO:DISK---
Filesystem 1024-blocks Used Available Capacity Mounted
C: 500000000 200000000 300000000 40% C:\
D: 1000000000 250000000 750000000 25% D:\
---PORTICO:NVIDIA---
NVIDIA GeForce RTX 4090, 12, 2048, 24564, 41
"#;
        let snap = parse_probe_output(Uuid::new_v4(), raw);
        let sys = snap.system_info.expect("sys");
        assert_eq!(sys.os_name.as_deref(), Some("Microsoft Windows 11 Pro"));
        assert_eq!(sys.cpu_cores, Some(32));
        assert_eq!(sys.uptime_secs, Some(7200));
        assert_eq!(snap.cpu_percent, Some(18.0));
        let mem = snap.memory.expect("mem");
        assert_eq!(mem.total_bytes, 67_108_864 * 1024);
        assert_eq!(mem.used_bytes, (67_108_864 - 41_943_040) * 1024);
        assert_eq!(snap.disks.len(), 2);
        assert_eq!(snap.disks[0].mount_point, r"C:\");
        assert_eq!(snap.disks[1].mount_point, r"D:\");
        assert_eq!(snap.gpus.len(), 1);
        assert_eq!(snap.gpus[0].name, "NVIDIA GeForce RTX 4090");
    }
}
