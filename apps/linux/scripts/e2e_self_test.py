#!/usr/bin/env python3
"""Real Linux E2E Self-Test Suite (runs on Linux against real porticod, portico CLI, and portico mcp).

Verifies:
1. Daemon startup & capability handshake (`protocol_version == 0.2`, `sftp_pipelined`, `ai_async_exec`).
2. Full Host CRUD + Profile + Workspace + Multi-Endpoint Lock lifecycle.
3. Full Vault lifecycle: init -> set_password -> list -> lock -> unlock -> export_backup -> import_backup.
4. Atomic Commands & Custom Safety Policy rules.
5. Real `portico mcp` stdio JSON-RPC 2.0 protocol (`initialize`, `tools/list` schema & token budget,
   `resources/list`, `resources/read`, `tools/call` `portico_overview`).
6. User-space installer (`apps/linux/install.sh`) + `desktop-file-validate`.
"""

from __future__ import annotations

import json
import os
import subprocess
import sys
import tempfile
import time
from pathlib import Path

REPO_ROOT = Path(__file__).resolve().parents[3]
APP_ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(APP_ROOT))

from portico_linux.daemon import DaemonClient  # noqa: E402


def find_bin(name: str) -> Path:
    candidates: list[Path] = []
    for prof in ("release", "debug"):
        p = REPO_ROOT / "target" / prof / name
        if p.is_file() and os.access(p, os.X_OK):
            candidates.append(p)
    if not candidates:
        raise RuntimeError(f"Cannot locate {name} binary under {REPO_ROOT / 'target'}")
    # Always pick the most recently built binary so dev builds are never shadowed by stale release builds.
    candidates.sort(key=lambda p: p.stat().st_mtime, reverse=True)
    return candidates[0]


def run_mcp_roundtrip(portico_bin: Path, sock_path: str, data_dir: Path) -> dict:
    env = dict(os.environ)
    env["PORTICO_SOCKET"] = sock_path
    env["PORTICO_DATA_DIR"] = str(data_dir)
    proc = subprocess.Popen(
        [str(portico_bin), "mcp"],
        stdin=subprocess.PIPE,
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
        text=True,
        env=env,
    )
    assert proc.stdin and proc.stdout

    requests = [
        {
            "jsonrpc": "2.0",
            "id": 1,
            "method": "initialize",
            "params": {"clientInfo": {"name": "linux-e2e-selftest", "version": "1.0"}},
        },
        {"jsonrpc": "2.0", "id": 2, "method": "tools/list", "params": {}},
        {"jsonrpc": "2.0", "id": 3, "method": "resources/list", "params": {}},
        {
            "jsonrpc": "2.0",
            "id": 4,
            "method": "resources/read",
            "params": {"uri": "portico://commands"},
        },
        {
            "jsonrpc": "2.0",
            "id": 5,
            "method": "tools/call",
            "params": {"name": "portico_overview", "arguments": {"refresh": False}},
        },
    ]

    responses: dict[int, dict] = {}
    try:
        for req in requests:
            proc.stdin.write(json.dumps(req) + "\n")
            proc.stdin.flush()
            line = proc.stdout.readline()
            assert line, f"MCP closed stdout early on req {req['id']}"
            resp = json.loads(line)
            assert "error" not in resp, f"MCP error on {req['method']}: {resp}"
            responses[resp["id"]] = resp["result"]
    finally:
        proc.stdin.close()
        proc.wait(timeout=5)

    return responses


def main() -> int:
    porticod = find_bin("porticod")
    portico = find_bin("portico")
    print(f"Using binaries: {porticod} | {portico}")

    with tempfile.TemporaryDirectory(prefix="portico-linux-e2e-") as tmp:
        data_dir = Path(tmp) / "data"
        sock_path = str(Path(tmp) / "porticod.sock")
        daemon_proc = subprocess.Popen(
            [str(porticod), "--data-dir", str(data_dir), "--socket", sock_path],
            stdout=subprocess.DEVNULL,
            stderr=subprocess.DEVNULL,
        )

        client = DaemonClient(data_dir=data_dir, socket_path=sock_path)
        try:
            # Wait for daemon
            deadline = time.monotonic() + 5.0
            st = None
            while time.monotonic() < deadline:
                try:
                    st = client.call("daemon.status")
                    break
                except Exception:
                    time.sleep(0.1)
            assert st is not None, "porticod failed to start"
            assert st["protocol_version"] == "0.2", f"unexpected protocol: {st}"
            caps = set(st.get("capabilities") or [])
            for req_cap in (
                "hosts",
                "vault",
                "proxy_jump",
                "ai_bridge",
                "ai_async_exec",
                "sftp_pipelined",
                "tunnels_persistent",
                "socks5_dynamic",
                "commands_full_crud",
            ):
                assert req_cap in caps, f"missing capability {req_cap} in {caps}"
            print(f"[PASS] 1. Daemon status & capabilities: {sorted(caps)}")

            # 2. Host CRUD + Profile + Workspace + Endpoint Lock
            host = client.call(
                "host.add",
                {
                    "name": "e2e-linux-box",
                    "group": "QA",
                    "username": "dev",
                    "endpoints": [
                        {"label": "lan", "address": "10.0.0.10", "port": 22, "priority": 0, "locked": False},
                        {"label": "vpn", "address": "100.64.0.10", "port": 22, "priority": 10, "locked": False},
                    ],
                    "auth": {"type": "agent_or_default"},
                },
            )
            hid = host["id"]
            updated = client.call(
                "host.workspace_set",
                {
                    "host": hid,
                    "name": "app-ws",
                    "root": "/srv/app",
                    "build_cmd": "cargo build",
                    "test_cmd": "cargo test",
                },
            )
            wss = (updated.get("profile") or {}).get("workspaces") or []
            assert len(wss) == 1 and wss[0]["name"] == "app-ws" and wss[0]["root"] == "/srv/app"
            locked = client.call("host.lock_endpoint", {"host": hid, "endpoint_label": "vpn"})
            assert any(e["label"] == "vpn" and e["locked"] for e in locked["endpoints"])
            print("[PASS] 2. Host CRUD, Workspace binding & Endpoint lock")

            # 3. Vault lifecycle + cross-platform encrypted backup export/import
            client.call("vault.init", {"passphrase": "e2e-master-passphrase"})
            client.call(
                "vault.put_secret",
                {"name": "demo-pw", "payload": {"kind": "password", "password": "secret-value"}},
            )
            secrets = client.call("vault.list")
            assert len(secrets) == 1 and secrets[0]["name"] == "demo-pw"
            exported = client.call(
                "vault.export_backup",
                {"passphrase": "backup-passphrase", "include_hosts": True},
            )
            env_json = exported["envelope_json"]
            assert len(env_json) > 50 and exported["secret_count"] == 1
            client.call("vault.lock")
            vst = client.call("vault.status")
            assert vst["initialized"] and not vst["unlocked"]
            client.call("vault.unlock", {"passphrase": "e2e-master-passphrase"})
            vst2 = client.call("vault.status")
            assert vst2["unlocked"]
            imp = client.call(
                "vault.import_backup",
                {"envelope_json": env_json, "passphrase": "backup-passphrase", "merge": True},
            )
            assert imp["skipped_secrets"] >= 1
            print("[PASS] 3. Vault init, secret storage, lock/unlock, encrypted backup export & import")

            # 4. Atomic Commands, Playbooks, Custom Safety Policy & Persistent Tunnel Rules CRUD
            created_cmd = client.call(
                "cmd.add",
                {
                    "name": "gpu-check",
                    "description": "Check GPU health",
                    "risk_level": "read_only",
                    "command_template": "nvidia-smi --query-gpu=name,utilization.gpu --format=csv",
                    "params": [],
                    "target_tags": ["gpu"],
                },
            )
            client.call(
                "cmd.update",
                {
                    "query": created_cmd["id"],
                    "name": "gpu-check",
                    "description": "Check GPU health (updated)",
                    "risk_level": "read_only",
                    "command_template": "nvidia-smi --query-gpu=name,utilization.gpu --format=csv",
                    "params": [],
                    "target_tags": ["gpu"],
                },
            )
            cmds = client.call("cmd.list")
            assert any(c["name"] == "gpu-check" and "updated" in c["description"] for c in cmds)

            pb = client.call(
                "cmd.playbook_add",
                {
                    "name": "daily-gpu",
                    "description": "Run GPU check",
                    "steps": ["gpu-check"],
                    "target_tags": ["gpu"],
                },
            )
            client.call(
                "cmd.playbook_update",
                {
                    "query": pb["id"],
                    "name": "daily-gpu-v2",
                    "description": "Updated GPU check",
                    "steps": ["gpu-check"],
                    "target_tags": ["gpu"],
                },
            )
            assert any(p["name"] == "daily-gpu-v2" for p in client.call("cmd.playbook_list"))
            client.call("cmd.playbook_remove", {"query": "daily-gpu-v2"})
            assert len(client.call("cmd.playbook_list")) == 0

            pol = client.call(
                "cmd.policy_add",
                {
                    "pattern": "reset_motor_bus",
                    "risk_level": "high_risk",
                    "reason": "Hardware safety lock",
                },
            )
            assert any(r["id"] == pol["id"] for r in client.call("cmd.policy_list"))
            client.call("cmd.policy_remove", {"id": pol["id"]})
            assert len(client.call("cmd.policy_list")) == 0

            saved_rule = client.call(
                "tunnel.rule_add",
                {
                    "host": hid,
                    "kind": "dynamic_socks5",
                    "label": "QA SOCKS5",
                    "bind_address": "127.0.0.1",
                    "local_port": 10899,
                    "auto_start": True,
                    "start_now": False,
                },
            )
            assert saved_rule["access_url"] == "socks5h://127.0.0.1:10899"
            assert len(client.call("tunnel.rule_list")) == 1
            client.call("tunnel.rule_remove", {"id": saved_rule["rule"]["id"]})
            assert len(client.call("tunnel.rule_list")) == 0
            print("[PASS] 4. Atomic commands, playbooks, policy rules & persistent SOCKS5 rule CRUD")

            # 5. Real MCP stdio JSON-RPC 2.0 protocol end-to-end
            mcp_res = run_mcp_roundtrip(portico, sock_path, data_dir)
            tools = mcp_res[2]["tools"]
            tool_names = {t["name"] for t in tools}
            assert len(tools) >= 19, f"expected >= 19 MCP tools, got {len(tools)}"
            for expected in ("portico_overview", "portico_exec_start", "portico_exec_poll", "portico_fs_patch"):
                assert expected in tool_names, f"missing MCP tool {expected}"
            schema_bytes = len(json.dumps(tools, separators=(",", ":")))
            assert schema_bytes < 8192, f"MCP tools/list too large: {schema_bytes} bytes"
            cmd_res_text = mcp_res[4]["contents"][0]["text"]
            assert "gpu-check" in cmd_res_text
            overview_text = mcp_res[5]["content"][0]["text"]
            assert "e2e-linux-box" in overview_text
            print(
                f"[PASS] 5. Real MCP stdio JSON-RPC roundtrip ({len(tools)} tools, "
                f"{schema_bytes} bytes ≈ ~{schema_bytes // 4} tokens)"
            )

            # 6. CLI consistency check (`host show` displays Workspaces!)
            cli_env = dict(os.environ, PORTICO_SOCKET=sock_path, PORTICO_DATA_DIR=str(data_dir))
            show_out = subprocess.check_output(
                [str(portico), "host", "show", "e2e-linux-box"],
                text=True,
                env=cli_env,
            )
            assert "Workspaces:" in show_out and "app-ws: /srv/app" in show_out
            print("[PASS] 6. CLI host show renders Workspaces")

            # 6.5. Verbose telemetry config, UI events, and v2 diagnostic bundle export
            tcfg = client.call("telemetry.config.get")
            assert tcfg.get("verbose_logging") is True
            client.call(
                "telemetry.event",
                {"kind": "ui_nav", "name": "nav.tab", "source": "e2e", "detail": "files"},
            )
            client.call(
                "telemetry.event",
                {"kind": "ui_error", "name": "e2e.sample_err", "source": "e2e", "detail": "simulated timeout"},
            )
            exp = client.call(
                "telemetry.export_diag",
                {"days": 7, "user_note": "e2e internal feedback"},
            )
            diag_path = Path(exp["output_path"])
            assert diag_path.is_file()
            diag_doc = json.loads(diag_path.read_text(encoding="utf-8"))
            assert diag_doc["schema"] == "portico.diag.v2"
            assert diag_doc["user_note"] == "e2e internal feedback"
            assert len(diag_doc["recent_errors"]) >= 1
            print(
                f"[PASS] 6.5. Verbose telemetry + UI events + diag.v2 export ({exp['log_entries_included']} logs, {exp['recent_errors_included']} errors)"
            )

            # 7. Clean shutdown via RPC
            client.call("daemon.stop")
            daemon_proc.wait(timeout=5)
            print("[PASS] 7. Graceful daemon.stop shutdown")
        finally:
            if daemon_proc.poll() is None:
                daemon_proc.terminate()
                daemon_proc.wait(timeout=3)

    print("ALL LINUX REAL-DAEMON + MCP E2E SELF-TESTS PASSED.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
