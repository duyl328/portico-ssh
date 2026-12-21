/// Fine-grained options for fast-path vs full telemetry probing.
#[derive(Debug, Clone, Copy)]
pub struct ProbeScriptOptions {
    pub collect_gpu: bool,
    pub collect_docker: bool,
    pub collect_docker_stats: bool,
    pub include_static_hw: bool,
    pub has_prev_cpu_sample: bool,
    pub has_prev_net_sample: bool,
}

impl Default for ProbeScriptOptions {
    fn default() -> Self {
        Self {
            collect_gpu: true,
            collect_docker: true,
            collect_docker_stats: true,
            include_static_hw: true,
            has_prev_cpu_sample: false,
            has_prev_net_sample: false,
        }
    }
}

/// Builds a strictly read-only, whitelisted POSIX sh probe command (full probe defaults).
pub fn build_probe_script(collect_gpu: bool, collect_docker: bool) -> String {
    build_probe_script_with_options(ProbeScriptOptions {
        collect_gpu,
        collect_docker,
        collect_docker_stats: collect_docker,
        include_static_hw: true,
        has_prev_cpu_sample: false,
        has_prev_net_sample: false,
    })
}

const POSIX_NET_SNIPPET: &str = "if [ -r /proc/uptime ]; then printf 'NET_UPTIME=%s\\n' \"$(cat /proc/uptime 2>/dev/null || true)\"; elif command -v perl >/dev/null 2>&1; then printf 'NET_TS_MS=%s\\n' \"$(perl -MTime::HiRes=time -e 'printf \"%.0f\\n\", time()*1000' 2>/dev/null || true)\"; fi; if [ -r /proc/net/dev ]; then echo 'NET_TOOL=proc'; cat /proc/net/dev 2>/dev/null || true; elif [ \"$(uname -s 2>/dev/null)\" = 'Darwin' ] && command -v netstat >/dev/null 2>&1; then echo 'NET_TOOL=darwin_netstat'; netstat -ibn 2>/dev/null || true; fi";

/// Builds an adaptive read-only POSIX sh probe command:
/// - Skips remote `sleep` entirely when a prior Linux `/proc/stat` counter is cached in `porticod`
///   (and never falls back to `sleep 1` on BusyBox/OpenWrt).
/// - Skips expensive static hardware (`udevadm` DIMM / DMI) once cached.
/// - Decouples slow `docker stats --no-stream` (~1.2s) from fast host status refreshes (`docker ps`).
pub fn build_probe_script_with_options(opts: ProbeScriptOptions) -> String {
    let mut parts = vec![
        "PATH=\"$PATH:/usr/local/bin:/opt/homebrew/bin:$HOME/.orbstack/bin:$HOME/.docker/bin\"".to_string(),
    ];
    if !opts.has_prev_net_sample {
        // Capture an early counter snapshot on the first probe so real-time RX/TX speed
        // is immediately available on frame 1 (using the natural SYS/CPU/MEM/DISK/Docker span).
        parts.push("echo '---PORTICO:NET_PRE---'".to_string());
        parts.push(POSIX_NET_SNIPPET.to_string());
    }
    parts.push("echo '---PORTICO:SYS---'".to_string());

    if opts.include_static_hw {
        parts.push("if [ -r /etc/os-release ]; then grep -m1 '^PRETTY_NAME=' /etc/os-release 2>/dev/null || true; elif command -v sw_vers >/dev/null 2>&1; then printf 'PRETTY_NAME=%s %s\\n' \"$(sw_vers -productName 2>/dev/null)\" \"$(sw_vers -productVersion 2>/dev/null)\"; else uname -s 2>/dev/null; fi".to_string());
        parts.push("printf 'PORTICO_UNAME=%s\\n' \"$(uname -rm 2>/dev/null)\"".to_string());
        parts.push("if [ -r /proc/cpuinfo ]; then grep -m1 -E '^(model name|Model|Hardware)[[:space:]]*:' /proc/cpuinfo 2>/dev/null || true; elif command -v sysctl >/dev/null 2>&1; then printf 'model name: %s\\n' \"$(sysctl -n machdep.cpu.brand_string 2>/dev/null || true)\"; fi".to_string());
        parts.push("printf 'PORTICO_CORES=%s\\n' \"$(nproc 2>/dev/null || sysctl -n hw.ncpu 2>/dev/null || getconf _NPROCESSORS_ONLN 2>/dev/null || true)\"".to_string());
        parts.push("if [ -r /sys/class/dmi/id/board_name ]; then printf 'PORTICO_BOARD=%s %s\\n' \"$(cat /sys/class/dmi/id/board_vendor 2>/dev/null || true)\" \"$(cat /sys/class/dmi/id/board_name 2>/dev/null || true)\"; elif command -v sysctl >/dev/null 2>&1; then printf 'PORTICO_BOARD=%s\\n' \"$(sysctl -n hw.model 2>/dev/null || true)\"; fi".to_string());
    }
    parts.push("if [ -r /proc/uptime ]; then printf 'PORTICO_UPTIME=%s\\n' \"$(cat /proc/uptime 2>/dev/null || true)\"; elif command -v sysctl >/dev/null 2>&1; then printf 'PORTICO_BOOT_RAW=%s\\n' \"$(sysctl -n kern.boottime 2>/dev/null || true)\"; printf 'PORTICO_NOW=%s\\n' \"$(date +%s 2>/dev/null || true)\"; fi".to_string());

    if opts.include_static_hw {
        parts.push("echo '---PORTICO:MEM_HW---'".to_string());
        parts.push("if command -v udevadm >/dev/null 2>&1; then udevadm info -q property -p /sys/devices/virtual/dmi/id 2>/dev/null | grep -E '^MEMORY_DEVICE_[0-9]+_(PRESENT|SIZE|TYPE|SPEED_MTS|CONFIGURED_SPEED_MTS|MANUFACTURER|PART_NUMBER)=' || true; fi".to_string());
    }

    parts.push("echo '---PORTICO:CPU---'".to_string());
    if opts.has_prev_cpu_sample {
        // 0ms zero-sleep Linux/OpenWrt `/proc/stat` counter read; delta is computed in daemon memory.
        parts.push("if [ -r /proc/stat ]; then head -n 1 /proc/stat; elif [ \"$(uname -s 2>/dev/null)\" = 'Darwin' ]; then top -l 2 -n 0 -s 0 2>/dev/null | grep 'CPU usage' | tail -n 1 || true; fi".to_string());
    } else {
        // First-sample fast path: try 0.12s subsecond sleep where supported, NEVER fall back to 1s BusyBox sleep.
        parts.push("if [ -r /proc/stat ]; then head -n 1 /proc/stat; if sleep 0.12 2>/dev/null; then head -n 1 /proc/stat; fi; elif [ \"$(uname -s 2>/dev/null)\" = 'Darwin' ]; then top -l 2 -n 0 -s 0 2>/dev/null | grep 'CPU usage' | tail -n 1 || true; fi".to_string());
    }

    parts.push("echo '---PORTICO:MEM---'".to_string());
    parts.push("if [ -r /proc/meminfo ]; then grep -E '^(MemTotal|MemAvailable|MemFree|Buffers|Cached):' /proc/meminfo; elif [ \"$(uname -s 2>/dev/null)\" = 'Darwin' ]; then printf 'PORTICO_DARWIN_MEMTOTAL=%s\\n' \"$(sysctl -n hw.memsize 2>/dev/null || true)\"; vm_stat 2>/dev/null || true; fi".to_string());
    parts.push("echo '---PORTICO:DISK---'".to_string());
    parts.push("df -PB1 2>/dev/null || df -Pk 2>/dev/null".to_string());

    if opts.collect_gpu {
        parts.push("echo '---PORTICO:NVIDIA---'".into());
        parts.push(
            "if command -v nvidia-smi >/dev/null 2>&1; then nvidia-smi --query-gpu=name,utilization.gpu,memory.used,memory.total,temperature.gpu --format=csv,noheader,nounits 2>/dev/null; fi".into(),
        );
        parts.push("echo '---PORTICO:JETSON---'".into());
        parts.push(
            "if [ -r /sys/devices/gpu.0/load ] || [ -r /sys/devices/platform/gpu.0/load ]; then \
               MODEL=$(tr -d '\\0' </proc/device-tree/model 2>/dev/null || echo 'Jetson GPU'); \
               LOAD=$(cat /sys/devices/gpu.0/load 2>/dev/null || cat /sys/devices/platform/gpu.0/load 2>/dev/null); \
               TEMP=''; \
               for z in /sys/class/thermal/thermal_zone*; do \
                 if [ -r \"$z/type\" ] && [ -r \"$z/temp\" ]; then \
                   T=$(cat \"$z/type\" 2>/dev/null); \
                   case \"$T\" in *GPU*|*gpu*|*AO*|*thermal*) TEMP=$(cat \"$z/temp\" 2>/dev/null); break;; esac; \
                 fi; \
               done; \
               printf '%s|%s|%s\\n' \"$MODEL\" \"$LOAD\" \"$TEMP\"; \
             fi".into(),
        );
    }

    if opts.collect_docker {
        // Detect BOTH Docker Server (dockerd / docker.service / /var/run/docker.sock / rootless)
        // AND Docker Desktop (~/.docker/desktop/docker.sock), even when stopped.
        parts.push("echo '---PORTICO:DOCKER_INFO---'".into());
        parts.push("printf 'CLI=%s\\n' \"$(command -v docker 2>/dev/null || true)\"".into());
        parts.push("printf 'ENGINE_BIN=%s\\n' \"$(command -v dockerd 2>/dev/null || true)\"".into());
        parts.push("printf 'ENGINE_SVC=%s\\n' \"$(systemctl is-active docker 2>/dev/null || true)\"".into());
        parts.push("printf 'ENGINE_UNIT=%s\\n' \"$(systemctl list-unit-files docker.service 2>/dev/null | grep -q docker.service && echo present || true)\"".into());
        parts.push("printf 'ENGINE_SOCK=%s\\n' \"$([ -S /var/run/docker.sock ] && echo present || true)\"".into());
        parts.push("printf 'ROOTLESS_SOCK=%s\\n' \"$([ -S \"/run/user/$(id -u)/docker.sock\" ] && echo present || true)\"".into());
        parts.push("printf 'DESKTOP_DIR=%s\\n' \"$([ -d \"$HOME/.docker/desktop\" ] && echo present || true)\"".into());
        parts.push("printf 'DESKTOP_SOCK=%s\\n' \"$([ -S \"$HOME/.docker/desktop/docker.sock\" ] && echo present || true)\"".into());

        // Fast `docker ps -a` (~30ms) always runs when Docker collection is enabled.
        parts.push("echo '---PORTICO:DOCKER_PS---'".into());
        parts.push(
            "if command -v docker >/dev/null 2>&1; then \
               FMT='{{.ID}}\\t{{.Names}}\\t{{.Image}}\\t{{.State}}\\t{{.Status}}\\t{{.Ports}}'; \
               if docker ps -a --format \"$FMT\" 2>/dev/null; then :; \
               elif [ -S /var/run/docker.sock ] && DOCKER_HOST=unix:///var/run/docker.sock docker ps -a --format \"$FMT\" 2>/dev/null; then :; \
               elif [ -S \"/run/user/$(id -u)/docker.sock\" ] && DOCKER_HOST=\"unix:///run/user/$(id -u)/docker.sock\" docker ps -a --format \"$FMT\" 2>/dev/null; then :; \
               elif [ -S \"$HOME/.docker/desktop/docker.sock\" ] && DOCKER_HOST=\"unix://$HOME/.docker/desktop/docker.sock\" docker ps -a --format \"$FMT\" 2>/dev/null; then :; \
               else \
                 if [ -S /var/run/docker.sock ]; then DOCKER_HOST=unix:///var/run/docker.sock docker ps -a --format \"$FMT\" 2>&1 || true; \
                 else docker ps -a --format \"$FMT\" 2>&1 || true; fi; \
               fi; \
             fi".into(),
        );

        // Slow `docker stats --no-stream` (~1.2s) only runs when explicitly requested (e.g., Containers view).
        if opts.collect_docker_stats {
            parts.push("echo '---PORTICO:DOCKER_STATS---'".into());
            parts.push(
                "if command -v docker >/dev/null 2>&1; then \
                   SFMT='{{.ID}}\\t{{.CPUPerc}}\\t{{.MemUsage}}\\t{{.MemPerc}}\\t{{.NetIO}}\\t{{.BlockIO}}'; \
                   docker stats --no-stream --format \"$SFMT\" 2>/dev/null \
                   || ([ -S /var/run/docker.sock ] && DOCKER_HOST=unix:///var/run/docker.sock docker stats --no-stream --format \"$SFMT\" 2>/dev/null) \
                   || ([ -S \"/run/user/$(id -u)/docker.sock\" ] && DOCKER_HOST=\"unix:///run/user/$(id -u)/docker.sock\" docker stats --no-stream --format \"$SFMT\" 2>/dev/null) \
                   || ([ -S \"$HOME/.docker/desktop/docker.sock\" ] && DOCKER_HOST=\"unix://$HOME/.docker/desktop/docker.sock\" docker stats --no-stream --format \"$SFMT\" 2>/dev/null) \
                   || true; \
                 fi".into(),
            );
        }
    }

    // Emit the post-probe network counters at the very end to maximize the in-script delta window.
    if !opts.has_prev_net_sample && opts.has_prev_cpu_sample {
        parts.push("sleep 0.12 2>/dev/null || true".to_string());
    }
    parts.push("echo '---PORTICO:NET---'".to_string());
    parts.push(POSIX_NET_SNIPPET.to_string());

    // Wrap strictly in single-quoted `sh -c '...'` so the remote login shell (bash/zsh/fish/csh)
    // never prematurely expands `$HOME`, `$(...)`, or local shell variables before POSIX `sh` runs.
    let body = parts.join("; ").replace('\'', "'\\''");
    format!("sh -c '{body}'")
}

/// Builds a strict read-only UTF-8 PowerShell probe encoded via `-EncodedCommand` (UTF-16LE Base64)
/// so Windows OpenSSH (`cmd.exe` default shell, including GBK/Chinese locales) executes cleanly
/// with zero quote-mangling or mojibake and emits the exact same `---PORTICO:*---` sections.
pub fn build_windows_probe_script(opts: ProbeScriptOptions) -> String {
    use base64::Engine;

    let mut lines: Vec<&str> = vec![
        "$ErrorActionPreference='SilentlyContinue'",
        "$ProgressPreference='SilentlyContinue'",
        "[Console]::OutputEncoding=[System.Text.Encoding]::UTF8",
    ];
    if !opts.has_prev_net_sample {
        lines.extend([
            "Write-Output '---PORTICO:NET_PRE---'",
            "Write-Output 'NET_TOOL=win_net'",
            "Write-Output ('NET_TS_MS='+[DateTimeOffset]::UtcNow.ToUnixTimeMilliseconds())",
            "$ns0=Get-NetAdapterStatistics -ErrorAction SilentlyContinue | Where-Object { $_.Name -notmatch 'Loopback|vEthernet' }; if($ns0){ $rx0=($ns0 | Measure-Object ReceivedBytes -Sum).Sum; $tx0=($ns0 | Measure-Object SentBytes -Sum).Sum; Write-Output ([string][int64]$rx0+'|'+[string][int64]$tx0) }",
        ]);
    }
    lines.extend([
        "$os=Get-CimInstance Win32_OperatingSystem",
        "$cpu=Get-CimInstance Win32_Processor | Select-Object -First 1",
    ]);

    if opts.include_static_hw {
        lines.extend([
            "Write-Output '---PORTICO:SYS---'",
            "if($os){Write-Output ('PRETTY_NAME='+$os.Caption); Write-Output ('PORTICO_UNAME='+$os.Version+' '+$env:PROCESSOR_ARCHITECTURE); $up=[int64]([DateTime]::Now - $os.LastBootUpTime).TotalSeconds; Write-Output ('PORTICO_UPTIME='+$up)}",
            "if($cpu){Write-Output ('model name: '+$cpu.Name.Trim()); Write-Output ('PORTICO_CORES='+$cpu.NumberOfLogicalProcessors)}",
        ]);
    } else {
        lines.extend([
            "Write-Output '---PORTICO:SYS---'",
            "if($os){$up=[int64]([DateTime]::Now - $os.LastBootUpTime).TotalSeconds; Write-Output ('PORTICO_UPTIME='+$up)}",
        ]);
    }

    lines.extend([
        "Write-Output '---PORTICO:CPU---'",
        "if($cpu -and $null -ne $cpu.LoadPercentage){Write-Output ('PORTICO_CPU_PCT='+$cpu.LoadPercentage)}",
        "Write-Output '---PORTICO:MEM---'",
        "if($os){Write-Output ('MemTotal: '+$os.TotalVisibleMemorySize+' kB'); Write-Output ('MemAvailable: '+$os.FreePhysicalMemory+' kB')}",
        "Write-Output '---PORTICO:DISK---'",
        "Write-Output 'Filesystem 1024-blocks Used Available Capacity Mounted'",
        "Get-CimInstance Win32_LogicalDisk -Filter 'DriveType=3' | ForEach-Object { if($_.Size -gt 0){ $t=[int64]($_.Size/1024); $a=[int64]($_.FreeSpace/1024); $u=$t-$a; $p=[int]($u*100/$t); Write-Output ($_.DeviceID+' '+$t+' '+$u+' '+$a+' '+$p+'% '+$_.DeviceID+'\\') } }",
    ]);

    if opts.collect_gpu {
        lines.extend([
            "Write-Output '---PORTICO:NVIDIA---'",
            "if(Get-Command nvidia-smi -ErrorAction SilentlyContinue){ nvidia-smi --query-gpu=name,utilization.gpu,memory.used,memory.total,temperature.gpu --format=csv,noheader,nounits 2>$null }",
        ]);
    }

    if opts.collect_docker {
        lines.extend([
            "Write-Output '---PORTICO:DOCKER_PS---'",
            r"if(Get-Command docker -ErrorAction SilentlyContinue){ docker ps -a --format '{{.ID}}\t{{.Names}}\t{{.Image}}\t{{.State}}\t{{.Status}}\t{{.Ports}}' 2>$null }",
        ]);
    }

    lines.extend([
        "Write-Output '---PORTICO:NET---'",
        "Write-Output 'NET_TOOL=win_net'",
        "Write-Output ('NET_TS_MS='+[DateTimeOffset]::UtcNow.ToUnixTimeMilliseconds())",
        "$ns=Get-NetAdapterStatistics -ErrorAction SilentlyContinue | Where-Object { $_.Name -notmatch 'Loopback|vEthernet' }; if($ns){ $rx=($ns | Measure-Object ReceivedBytes -Sum).Sum; $tx=($ns | Measure-Object SentBytes -Sum).Sum; Write-Output ([string][int64]$rx+'|'+[string][int64]$tx) }",
    ]);

    let ps = lines.join("; ");
    let utf16_bytes: Vec<u8> = ps.encode_utf16().flat_map(|u| u.to_le_bytes()).collect();
    let encoded = base64::engine::general_purpose::STANDARD.encode(utf16_bytes);
    format!("powershell -NoProfile -NonInteractive -OutputFormat Text -EncodedCommand {encoded}")
}
