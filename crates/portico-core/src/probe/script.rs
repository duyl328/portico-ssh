/// Builds a strictly read-only, whitelisted POSIX sh probe command.
/// Zero writes, zero remote agents, resilient across Ubuntu/Debian/Alpine/OpenWrt/Jetson.
pub fn build_probe_script(collect_gpu: bool, collect_docker: bool) -> String {
    let mut parts = vec![
        "PATH=\"$PATH:/usr/local/bin:/opt/homebrew/bin:$HOME/.orbstack/bin:$HOME/.docker/bin\"".to_string(),
        "echo '---PORTICO:SYS---'".to_string(),
        "if [ -r /etc/os-release ]; then grep -m1 '^PRETTY_NAME=' /etc/os-release 2>/dev/null || true; elif command -v sw_vers >/dev/null 2>&1; then printf 'PRETTY_NAME=%s %s\\n' \"$(sw_vers -productName 2>/dev/null)\" \"$(sw_vers -productVersion 2>/dev/null)\"; else uname -s 2>/dev/null; fi".to_string(),
        "printf 'PORTICO_UNAME=%s\\n' \"$(uname -rm 2>/dev/null)\"".to_string(),
        "if [ -r /proc/cpuinfo ]; then grep -m1 -E '^(model name|Model|Hardware)[[:space:]]*:' /proc/cpuinfo 2>/dev/null || true; elif command -v sysctl >/dev/null 2>&1; then printf 'model name: %s\\n' \"$(sysctl -n machdep.cpu.brand_string 2>/dev/null || true)\"; fi".to_string(),
        "printf 'PORTICO_CORES=%s\\n' \"$(nproc 2>/dev/null || sysctl -n hw.ncpu 2>/dev/null || getconf _NPROCESSORS_ONLN 2>/dev/null || true)\"".to_string(),
        "if [ -r /sys/class/dmi/id/board_name ]; then printf 'PORTICO_BOARD=%s %s\\n' \"$(cat /sys/class/dmi/id/board_vendor 2>/dev/null || true)\" \"$(cat /sys/class/dmi/id/board_name 2>/dev/null || true)\"; elif command -v sysctl >/dev/null 2>&1; then printf 'PORTICO_BOARD=%s\\n' \"$(sysctl -n hw.model 2>/dev/null || true)\"; fi".to_string(),
        "if [ -r /proc/uptime ]; then printf 'PORTICO_UPTIME=%s\\n' \"$(cat /proc/uptime 2>/dev/null || true)\"; elif command -v sysctl >/dev/null 2>&1; then printf 'PORTICO_BOOT_RAW=%s\\n' \"$(sysctl -n kern.boottime 2>/dev/null || true)\"; printf 'PORTICO_NOW=%s\\n' \"$(date +%s 2>/dev/null || true)\"; fi".to_string(),
        "echo '---PORTICO:MEM_HW---'".to_string(),
        "if command -v udevadm >/dev/null 2>&1; then udevadm info -q property -p /sys/devices/virtual/dmi/id 2>/dev/null | grep -E '^MEMORY_DEVICE_[0-9]+_(PRESENT|SIZE|TYPE|SPEED_MTS|CONFIGURED_SPEED_MTS|MANUFACTURER|PART_NUMBER)=' || true; fi".to_string(),
        "echo '---PORTICO:CPU---'".to_string(),
        "if [ -r /proc/stat ]; then head -n 1 /proc/stat; sleep 0.12 2>/dev/null || sleep 1; head -n 1 /proc/stat; elif [ \"$(uname -s 2>/dev/null)\" = 'Darwin' ]; then top -l 2 -n 0 -s 0 2>/dev/null | grep 'CPU usage' | tail -n 1 || true; fi".to_string(),
        "echo '---PORTICO:MEM---'".to_string(),
        "if [ -r /proc/meminfo ]; then grep -E '^(MemTotal|MemAvailable|MemFree|Buffers|Cached):' /proc/meminfo; elif [ \"$(uname -s 2>/dev/null)\" = 'Darwin' ]; then printf 'PORTICO_DARWIN_MEMTOTAL=%s\\n' \"$(sysctl -n hw.memsize 2>/dev/null || true)\"; vm_stat 2>/dev/null || true; fi".to_string(),
        "echo '---PORTICO:DISK---'".to_string(),
        "df -PB1 2>/dev/null || df -Pk 2>/dev/null".to_string(),
    ];

    if collect_gpu {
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

    if collect_docker {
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

        // Try active context first, then explicitly fall back across Docker Server, Rootless, and Docker Desktop sockets.
        parts.push("echo '---PORTICO:DOCKER_PS---'".into());
        parts.push(
            "if command -v docker >/dev/null 2>&1; then \
               FMT='{{.ID}}\\t{{.Names}}\\t{{.Image}}\\t{{.State}}\\t{{.Status}}'; \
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

        parts.push("echo '---PORTICO:DOCKER_STATS---'".into());
        parts.push(
            "if command -v docker >/dev/null 2>&1; then \
               SFMT='{{.ID}}\\t{{.CPUPerc}}\\t{{.MemUsage}}'; \
               docker stats --no-stream --format \"$SFMT\" 2>/dev/null \
               || ([ -S /var/run/docker.sock ] && DOCKER_HOST=unix:///var/run/docker.sock docker stats --no-stream --format \"$SFMT\" 2>/dev/null) \
               || ([ -S \"/run/user/$(id -u)/docker.sock\" ] && DOCKER_HOST=\"unix:///run/user/$(id -u)/docker.sock\" docker stats --no-stream --format \"$SFMT\" 2>/dev/null) \
               || ([ -S \"$HOME/.docker/desktop/docker.sock\" ] && DOCKER_HOST=\"unix://$HOME/.docker/desktop/docker.sock\" docker stats --no-stream --format \"$SFMT\" 2>/dev/null) \
               || true; \
             fi".into(),
        );
    }

    // Wrap strictly in single-quoted `sh -c '...'` so the remote login shell (bash/zsh/fish/csh)
    // never prematurely expands `$HOME`, `$(...)`, or local shell variables before POSIX `sh` runs.
    let body = parts.join("; ").replace('\'', "'\\''");
    format!("sh -c '{body}'")
}
