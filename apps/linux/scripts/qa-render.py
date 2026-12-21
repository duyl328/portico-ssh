#!/usr/bin/env python3
"""Visual QA harness for Portico Linux GTK4 + Libadwaita app.

Starts a deterministic mock porticod Unix socket populated with realistic multi-host
telemetry (including RTX 5090, Jetson Orin, Docker containers, SFTP listing, tunnels,
and pending AI L3 approval), then renders real GTK4+Libadwaita PNG screenshots.
"""

from __future__ import annotations

import json
import os
import socket
import subprocess
import sys
import tempfile
import threading
import time
from pathlib import Path

APP_ROOT = Path(__file__).resolve().parents[1]
LAUNCHER = APP_ROOT / "portico-linux"

HOSTS = [
    {
        "id": "9110fcc4-8d80-4f07-8e8c-fafd3942c21d",
        "name": "5090-workstation",
        "alias": "5090",
        "group": "GPU Lab",
        "tags": ["rtx-5090", "ubuntu-26.04", "docker"],
        "username": "dev",
        "auth": {"type": "external_key_file", "path": "~/.ssh/id_ed25519_gpu_lab"},
        "endpoints": [
            {
                "id": "ep-lan",
                "label": "LAN",
                "address": "10.0.0.50",
                "port": 22,
                "priority": 0,
                "locked": False,
            },
            {
                "id": "ep-vpn",
                "label": "Tailscale",
                "address": "100.88.12.50",
                "port": 22,
                "priority": 10,
                "locked": False,
            },
        ],
        "profile": {
            "purpose": "Linux GTK4 development & RTX 5090 model workstation",
            "hardware": "NVIDIA GeForce RTX 5090 32GB · 60 GiB RAM",
            "os_hint": "Ubuntu 26.04.1 LTS",
            "work_dir": "/home/dev/src/portico-linux",
            "key_services": ["docker", "ollama", "vllm"],
            "cautions": ["Multi-user GPU server: do not reboot or kill Xwayland"],
            "workspaces": [
                {
                    "name": "portico-linux",
                    "root_path": "/home/dev/src/portico-linux",
                    "build_cmd": "cargo build --workspace",
                    "test_cmd": "cargo test --workspace",
                }
            ],
        },
        "probe_policy": {"mode": "focus_auto", "interval_secs": 5, "collect_docker": True, "collect_gpu": True},
    },
    {
        "id": "22222222-8d80-4f07-8e8c-fafd3942c21d",
        "name": "go2-jetson-03",
        "alias": "go2",
        "group": "Robots",
        "tags": ["jetson-orin", "ros2"],
        "username": "unitree",
        "auth": {"type": "vault_secret", "secret_id": "sec-1"},
        "endpoints": [
            {"id": "ep-w", "label": "Wired", "address": "192.168.123.18", "port": 22, "priority": 0, "locked": True},
        ],
        "profile": {
            "purpose": "Quadruped robot onboard compute (ROS 2 Humble)",
            "hardware": "Jetson Orin NX 16GB",
            "os_hint": "Ubuntu 22.04 LTS",
            "work_dir": "/opt/dog_ws",
            "cautions": ["Do not activate motor controller while robot is off stand"],
        },
        "probe_policy": {"mode": "focus_auto", "interval_secs": 5, "collect_docker": True, "collect_gpu": True},
    },
    {
        "id": "33333333-8d80-4f07-8e8c-fafd3942c21d",
        "name": "gomami-jp",
        "alias": "jp",
        "group": "Cloud VPS",
        "tags": ["vps", "docker"],
        "username": "root",
        "auth": {"type": "vault_secret", "secret_id": "sec-2"},
        "endpoints": [
            {"id": "ep-pub", "label": "Public", "address": "14.137.229.75", "port": 22, "priority": 0, "locked": False},
        ],
        "profile": {"purpose": "Tokyo edge reverse proxy", "os_hint": "Debian 12"},
        "probe_policy": {"mode": "manual", "interval_secs": 15, "collect_docker": True, "collect_gpu": False},
    },
]

SNAPSHOTS = [
    {
        "host_id": HOSTS[0]["id"],
        "reachable": True,
        "active_endpoint": {"endpoint_id": "ep-lan", "label": "LAN", "address": "10.0.0.50", "port": 22, "rtt_ms": 22},
        "system_info": {
            "os_name": "Ubuntu 26.04.1 LTS",
            "kernel": "7.0.0-48-generic",
            "arch": "x86_64",
            "cpu_model": "AMD Ryzen 9 9950X 16-Core",
            "cpu_cores": 32,
            "uptime_secs": 814200,
        },
        "cpu_percent": 14.2,
        "memory": {"used_bytes": int(16.2 * 1024**3), "total_bytes": int(59.4 * 1024**3)},
        "disks": [
            {"mount": "/", "used_bytes": int(579 * 1024**3), "total_bytes": int(937 * 1024**3)},
            {"mount": "/mnt/ai-models", "used_bytes": int(676 * 1024**3), "total_bytes": int(1921 * 1024**3)},
            {"mount": "/mnt/ai-model-archive", "used_bytes": int(214 * 1024**3), "total_bytes": int(1744 * 1024**3)},
        ],
        "gpus": [
            {
                "name": "NVIDIA GeForce RTX 5090",
                "utilization_percent": 38.0,
                "temperature_c": 46.0,
                "memory_used_bytes": int(11.4 * 1024**3),
                "memory_total_bytes": int(32.0 * 1024**3),
            }
        ],
        "containers": [
            {"id": "c1", "name": "vllm-qwen3", "image": "vllm/vllm-openai:latest", "state": "running", "status": "Up 6 days", "cpu_percent": 12.4, "memory_usage": "9.8 GiB"},
            {"id": "c2", "name": "open-webui", "image": "ghcr.io/open-webui/open-webui:main", "state": "running", "status": "Up 6 days", "cpu_percent": 1.1, "memory_usage": "412 MiB"},
            {"id": "c3", "name": "comfyui-batch", "image": "local/comfyui:cuda13", "state": "exited", "status": "Exited (0) 2 hours ago"},
        ],
    },
    {
        "host_id": HOSTS[1]["id"],
        "reachable": True,
        "active_endpoint": {"endpoint_id": "ep-w", "label": "Wired", "address": "192.168.123.18", "port": 22, "rtt_ms": 3},
        "system_info": {"os_name": "Ubuntu 22.04 (Jetson)", "arch": "aarch64", "uptime_secs": 4200},
        "cpu_percent": 41.5,
        "gpus": [{"name": "Orin NX iGPU", "utilization_percent": 62.0, "temperature_c": 54.0}],
        "disks": [],
        "containers": [],
    },
    {
        "host_id": HOSTS[2]["id"],
        "reachable": True,
        "active_endpoint": {"endpoint_id": "ep-pub", "label": "Public", "address": "14.137.229.75", "port": 22, "rtt_ms": 68},
        "system_info": {"os_name": "Debian 12", "arch": "x86_64", "uptime_secs": 2419200},
        "cpu_percent": 2.4,
        "gpus": [],
        "disks": [],
        "containers": [],
    },
]

SFTP_ENTRIES = [
    {"name": "apps", "path": "/home/dev/src/portico-linux/apps", "is_dir": True, "is_symlink": False, "permissions": "drwxr-xr-x", "size_bytes": 4096},
    {"name": "crates", "path": "/home/dev/src/portico-linux/crates", "is_dir": True, "is_symlink": False, "permissions": "drwxr-xr-x", "size_bytes": 4096},
    {"name": "docs", "path": "/home/dev/src/portico-linux/docs", "is_dir": True, "is_symlink": False, "permissions": "drwxr-xr-x", "size_bytes": 4096},
    {"name": "scripts", "path": "/home/dev/src/portico-linux/scripts", "is_dir": True, "is_symlink": False, "permissions": "drwxr-xr-x", "size_bytes": 4096},
    {"name": "Cargo.toml", "path": "/home/dev/src/portico-linux/Cargo.toml", "is_dir": False, "is_symlink": False, "permissions": "-rw-r--r--", "size_bytes": 1185},
    {"name": "Cargo.lock", "path": "/home/dev/src/portico-linux/Cargo.lock", "is_dir": False, "is_symlink": False, "permissions": "-rw-r--r--", "size_bytes": 65261},
    {"name": ".gitignore", "path": "/home/dev/src/portico-linux/.gitignore", "is_dir": False, "is_symlink": False, "permissions": "-rw-r--r--", "size_bytes": 87},
]


def handle_rpc(method: str, params: dict) -> object:
    if method == "daemon.status":
        return {
            "version": "0.1.0",
            "protocol_version": "0.1",
            "pid": os.getpid(),
            "data_dir": "/tmp/portico-qa",
            "socket_path": "/tmp/portico-qa.sock",
            "host_count": len(HOSTS),
            "vault_initialized": True,
            "vault_unlocked": True,
        }
    if method == "host.list":
        return HOSTS
    if method == "host.snapshots":
        return SNAPSHOTS
    if method == "host.snapshot":
        hid = params.get("host")
        return next((s for s in SNAPSHOTS if s["host_id"] == hid), SNAPSHOTS[0])
    if method == "sftp.list":
        return {"path": "/home/dev/src/portico-linux", "entries": SFTP_ENTRIES}
    if method == "transfer.list":
        return []
    if method == "ai.tunnel_list":
        return [
            {
                "id": "tun-1",
                "host_name": "5090-workstation",
                "local_port": 18080,
                "remote_host": "127.0.0.1",
                "remote_port": 8000,
            }
        ]
    if method == "host.listening_ports":
        return [
            {"port": 8000, "process": "vllm-openai", "bind_address": "0.0.0.0", "protocol": "tcp"},
            {"port": 3000, "process": "open-webui", "bind_address": "127.0.0.1", "protocol": "tcp"},
            {"port": 22, "process": "sshd", "bind_address": "0.0.0.0", "protocol": "tcp"},
        ]
    if method == "approval.list":
        return [
            {
                "id": "appr-demo-1",
                "host_name": "5090-workstation",
                "risk": "high_risk",
                "command": "sudo apt install -y gir1.2-vte-3.91",
                "reason": "high-risk command 'sudo' requires explicit confirmation",
                "state": "pending",
            }
        ]
    if method == "config.ai_approval.get":
        return {"mode": "guard_high_risk"}
    if method == "cmd.list":
        return [
            {
                "id": "cmd-1",
                "name": "gpu-health",
                "description": "Query NVIDIA RTX 5090 utilization, VRAM and temperature",
                "risk_level": "read_only",
                "command_template": "nvidia-smi --query-gpu=name,utilization.gpu,temperature.gpu --format=csv",
                "target_tags": ["gpu"],
            },
            {
                "id": "cmd-2",
                "name": "docker-restart-vllm",
                "description": "Restart vLLM inference container safely",
                "risk_level": "controlled",
                "command_template": "docker restart vllm-qwen3",
                "target_tags": ["docker"],
            },
        ]
    if method == "telemetry.stats":
        return {
            "total_rpcs": 184,
            "ssh_pool_reuse_pct": 94.5,
            "ai_raw_bytes": 482000,
            "ai_compacted_bytes": 62400,
        }
    if method == "vault.status":
        return {"initialized": True, "unlocked": True, "secret_count": 2}
    if method == "vault.list":
        return [
            {"id": "sec-11111111", "name": "5090-dedicated-ed25519", "kind": "ssh_key"},
            {"id": "sec-22222222", "name": "go2-jetson-ed25519", "kind": "ssh_key"},
        ]
    if method == "ai.activity":
        return {
            "active_sessions": [{"id": "sess-1", "client": "antigravity"}],
            "recent_events": [
                {"method": "ai.inspect", "host": "5090-workstation", "status": "ok", "duration_ms": 42, "summary": "Ubuntu 26.04.1 LTS · RTX 5090"},
                {"method": "ai.fs_patch", "host": "5090-workstation", "status": "ok", "duration_ms": 88, "summary": "ai_dispatch.rs (+1/-1)"},
                {"method": "ai.exec", "host": "5090-workstation", "status": "ok", "duration_ms": 18900, "summary": "cargo test --workspace (52 passed)"},
            ],
        }
    return {}


def main() -> int:
    out_dir = Path(sys.argv[1]) if len(sys.argv) > 1 else Path("/tmp/portico-gtk4-shots")
    out_dir.mkdir(parents=True, exist_ok=True)

    with tempfile.TemporaryDirectory(prefix="portico-qa-") as tmp:
        sock_path = str(Path(tmp) / "porticod.sock")
        srv = socket.socket(socket.AF_UNIX, socket.SOCK_STREAM)
        srv.bind(sock_path)
        srv.listen(16)
        stop = threading.Event()

        def _serve() -> None:
            srv.settimeout(0.2)
            while not stop.is_set():
                try:
                    conn, _ = srv.accept()
                except (TimeoutError, socket.timeout):
                    continue
                with conn:
                    raw = conn.recv(65536).decode("utf-8").strip()
                    if not raw:
                        continue
                    req = json.loads(raw)
                    res = handle_rpc(req["method"], req.get("params") or {})
                    resp = {"id": req["id"], "result": res}
                    conn.sendall((json.dumps(resp) + "\n").encode("utf-8"))

        thread = threading.Thread(target=_serve, daemon=True)
        thread.start()

        broadway = subprocess.Popen(
            ["gtk4-broadwayd", ":19", "--port", "18089"],
            stdout=subprocess.DEVNULL,
            stderr=subprocess.DEVNULL,
        )
        time.sleep(0.6)

        env = dict(os.environ)
        env.update(
            {
                "GDK_BACKEND": "broadway",
                "BROADWAY_DISPLAY": ":19",
                "GSK_RENDERER": "cairo",
            }
        )

        shots = [
            ("01-fleet-grid-light.png", "fleet", None, False),
            ("02-fleet-grid-dark.png", "fleet", None, True),
            ("03-host-overview-dark.png", "overview", None, True),
            ("04-terminal-dark.png", "terminal", None, True),
            ("05-docker-dark.png", "docker", None, True),
            ("06-files-light.png", "files", None, False),
            ("07-tunnels-dark.png", "tunnels", None, True),
            ("08-ai-center-dark.png", "ai", None, True),
            ("09-dialog-vault-dark.png", "overview", "vault", True),
            ("10-dialog-auth-light.png", "overview", "auth", False),
        ]

        try:
            for filename, tab, dialog, dark in shots:
                cmd = [
                    str(LAUNCHER),
                    "--data-dir",
                    tmp,
                    "--socket",
                    sock_path,
                    "--tab",
                    tab,
                    "--screenshot",
                    str(out_dir / filename),
                ]
                if dialog:
                    cmd.extend(["--dialog", dialog])
                if dark:
                    cmd.append("--dark")
                proc = subprocess.run(cmd, env=env, capture_output=True, text=True, timeout=25)
                print(proc.stdout.strip())
                if proc.returncode != 0:
                    print(proc.stderr.strip(), file=sys.stderr)
        finally:
            broadway.terminate()
            broadway.wait(timeout=3)
            stop.set()
            thread.join(timeout=2)
            srv.close()

    return 0


if __name__ == "__main__":
    raise SystemExit(main())
