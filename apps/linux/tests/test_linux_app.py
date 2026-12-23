"""Automated tests for Portico Linux GTK4 app (models, keystore, IPC client, mock daemon)."""

from __future__ import annotations

import json
import os
import socket
import sys
import tempfile
import threading
import unittest
from pathlib import Path

APP_ROOT = Path(__file__).resolve().parents[1]
if str(APP_ROOT) not in sys.path:
    sys.path.insert(0, str(APP_ROOT))

from portico_linux.daemon import DaemonClient, DaemonError, resolve_default_socket  # noqa: E402
from portico_linux.models import (  # noqa: E402
    collect_session_summaries,
    event_session_key,
    filter_host_services,
    format_agent_badge,
    format_bytes,
    format_uptime,
    group_activity_events,
    host_display_group,
    host_matches_query,
    normalize_agent_name,
    primary_endpoint_label,
    rtt_badge_css_class,
    service_state_badge,
    sort_remote_entries,
)
from portico_linux.secrets import LinuxKeyStore  # noqa: E402


class ModelsTest(unittest.TestCase):
    def test_format_bytes_and_uptime(self) -> None:
        self.assertEqual(format_bytes(512), "512 B")
        self.assertEqual(format_bytes(1024 * 1024 * 15.5), "15.5 MiB")
        self.assertEqual(format_uptime(3665), "1h 1m")
        self.assertEqual(format_uptime(90000), "1d 1h")

    def test_host_helpers(self) -> None:
        host = {
            "name": "5090",
            "group": "imported",
            "username": "dev",
            "tags": ["gpu", "ubuntu"],
            "endpoints": [
                {"label": "pub", "address": "1.2.3.4", "port": 2222, "priority": 10, "locked": False},
                {"label": "lan", "address": "10.0.0.5", "port": 22, "priority": 0, "locked": False},
            ],
            "profile": {"purpose": "LLM training", "hardware": "RTX 5090"},
        }
        self.assertEqual(host_display_group(host), "Hosts")
        self.assertEqual(primary_endpoint_label(host), "10.0.0.5")
        self.assertTrue(host_matches_query(host, "rtx 5090"))
        self.assertTrue(host_matches_query(host, "10.0.0.5"))
        self.assertFalse(host_matches_query(host, "jetson"))
        self.assertEqual(rtt_badge_css_class(18), "portico-pill-ok")
        self.assertEqual(rtt_badge_css_class(80), "portico-pill-warn")
        self.assertEqual(rtt_badge_css_class(240), "portico-pill-danger")

    def test_sort_remote_entries_dirs_first_and_hidden_filter(self) -> None:
        entries = [
            {"name": "zebra.txt", "is_dir": False},
            {"name": ".env", "is_dir": False},
            {"name": "Beta", "is_dir": True},
            {"name": "alpha", "is_dir": True},
            {"name": "apple.py", "is_dir": False},
        ]
        visible = sort_remote_entries(entries, show_hidden=False)
        self.assertEqual([e["name"] for e in visible], ["alpha", "Beta", "apple.py", "zebra.txt"])
        all_items = sort_remote_entries(entries, show_hidden=True)
        self.assertEqual(
            [e["name"] for e in all_items],
            ["alpha", "Beta", ".env", "apple.py", "zebra.txt"],
        )

    def test_filter_host_services_and_badges(self) -> None:
        services = [
            {"name": "ai-worker.service", "state": "starting", "auto_start": True, "is_system": False},
            {"name": "nginx.service", "state": "running", "auto_start": True, "is_system": False},
            {"name": "systemd-journald.service", "state": "running", "auto_start": False, "is_system": True},
            {"name": "caddy.service", "state": "stopped", "auto_start": True, "is_system": False},
        ]
        active = filter_host_services(services, mode="active", include_system=False)
        self.assertEqual([s["name"] for s in active], ["ai-worker.service", "nginx.service"])
        starting = filter_host_services(services, mode="starting", include_system=False)
        self.assertEqual([s["name"] for s in starting], ["ai-worker.service"])
        autostart = filter_host_services(services, mode="autostart", include_system=False)
        self.assertEqual([s["name"] for s in autostart], ["ai-worker.service", "nginx.service", "caddy.service"])
        self.assertEqual(service_state_badge("starting"), ("Starting", "portico-pill-warn"))
        self.assertEqual(service_state_badge("failed"), ("Failed", "portico-pill-danger"))

    def test_ai_activity_attribution_session_summaries_and_grouping(self) -> None:
        self.assertEqual(normalize_agent_name("antigravity"), "Antigravity")
        self.assertEqual(normalize_agent_name("codex-cli"), "Codex")
        self.assertEqual(normalize_agent_name("Claude Desktop"), "Claude Code")
        self.assertEqual(normalize_agent_name("cli-ai"), "CLI")

        sessions = [
            {
                "session_id": "ai_aaaa1111",
                "client_name": "Antigravity",
                "agent_kind": "antigravity",
                "session_label": "portico-ssh",
                "call_count": 4,
            }
        ]
        events = [
            {
                "session_id": "ai_aaaa1111",
                "source": "Antigravity",
                "agent_kind": "antigravity",
                "session_label": "portico-ssh",
                "action": "exec",
                "command": "uptime",
                "task": "检查负载",
            },
            {
                "session_id": "ai_bbbb2222",
                "source": "codex-cli",
                "agent_kind": "codex",
                "session_label": "api-srv",
                "action": "fs_read",
                "command": "read app.py",
            },
            {
                "session_id": None,
                "source": "cli-ai",
                "action": "overview",
                "command": "overview",
            },
        ]

        summaries = collect_session_summaries(sessions, events)
        self.assertEqual(len(summaries), 3)
        self.assertTrue(summaries[0]["online"])
        self.assertEqual(summaries[0]["label"], "Antigravity · portico-ssh")
        self.assertEqual(summaries[0]["count"], 4)
        self.assertEqual(format_agent_badge(events[1]), "Codex · api-srv")
        self.assertEqual(event_session_key(events[2]), "agent:cli-ai")

        all_groups = group_activity_events(events)
        self.assertEqual([k for k, _ in all_groups], ["sess:ai_aaaa1111", "sess:ai_bbbb2222", "agent:cli-ai"])

        filtered_groups = group_activity_events(events, selected_session_key="sess:ai_bbbb2222")
        self.assertEqual(len(filtered_groups), 1)
        self.assertEqual(filtered_groups[0][1][0]["command"], "read app.py")


class KeyStoreTest(unittest.TestCase):
    def test_legacy_file_fallback_persists_with_0600(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            ks = LinuxKeyStore(Path(tmp))
            # Force legacy fallback by calling private saver directly for deterministic CI
            ks._save_legacy_file("test-device-key-256bit")
            self.assertEqual(ks._load_legacy_file(), "test-device-key-256bit")
            mode = os.stat(ks.legacy_path).st_mode & 0o777
            self.assertEqual(mode, 0o600)


class DaemonIpcRoundtripTest(unittest.TestCase):
    def test_json_rpc_over_unix_socket_ok_and_error(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            sock_path = str(Path(tmp) / "test.sock")
            srv = socket.socket(socket.AF_UNIX, socket.SOCK_STREAM)
            srv.bind(sock_path)
            srv.listen(4)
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
                        req = json.loads(raw)
                        if req["method"] == "daemon.status":
                            resp = {"id": req["id"], "result": {"version": "0.1.0", "host_count": 3}}
                        else:
                            resp = {
                                "id": req["id"],
                                "error": {"code": "invalid_input", "message": "unknown method"},
                            }
                        conn.sendall((json.dumps(resp) + "\n").encode("utf-8"))

            t = threading.Thread(target=_serve, daemon=True)
            t.start()
            try:
                client = DaemonClient(data_dir=Path(tmp), socket_path=sock_path)
                st = client.call("daemon.status")
                self.assertEqual(st["host_count"], 3)
                with self.assertRaises(DaemonError) as ctx:
                    client.call("nope.method")
                self.assertEqual(ctx.exception.code, "invalid_input")
            finally:
                stop.set()
                t.join(timeout=2)
                srv.close()

    def test_long_data_dir_falls_back_to_short_tmp_socket(self) -> None:
        long_dir = Path("/tmp/" + "a" * 110)
        sock = resolve_default_socket(long_dir)
        self.assertLessEqual(len(sock.encode("utf-8")), 96)


class LocalWatcherTest(unittest.TestCase):
    def test_watcher_detects_local_modification_and_triggers_upload_rpc(self) -> None:
        from portico_linux.local_watcher import LocalEditWatcher

        calls: list[tuple[str, dict]] = []

        class StubClient:
            def call_async(self, method, params, on_success=None, on_error=None, **_kw):
                calls.append((method, params))
                if on_success:
                    on_success({})

        toasts: list[str] = []
        with tempfile.TemporaryDirectory() as tmp:
            f = Path(tmp) / "config.yaml"
            f.write_text("port: 8080\n", encoding="utf-8")
            watcher = LocalEditWatcher(StubClient(), on_toast=toasts.append)  # type: ignore[arg-type]
            watcher.track("h1", "5090", "/etc/app/config.yaml", f)
            self.assertEqual(watcher.tracked_count(), 1)
            self.assertEqual(len(watcher.poll_once()), 0)

            f.write_text("port: 9090\n", encoding="utf-8")
            synced = watcher.poll_once()
            self.assertEqual(len(synced), 1)
            self.assertEqual(calls[0][0], "transfer.upload")
            self.assertEqual(calls[0][1]["remote_dir"], "/etc/app")
            self.assertTrue(any("Auto-synced" in t for t in toasts))

    def test_telemetry_tracker_and_crash_hook(self) -> None:
        import sys
        from portico_linux.telemetry import TelemetryTracker, install_crash_hook

        calls: list[tuple[str, dict]] = []

        class StubClient:
            def call_async(self, method, params, on_success=None, on_error=None, timeout=5.0):
                calls.append((method, params))
                if on_success:
                    on_success({"ok": True})

        tracker = TelemetryTracker(StubClient())
        tracker.track("ui_nav", name="nav.tab", detail="files", duration_ms=12)
        tracker.track_error("sftp.list", "timeout")
        self.assertEqual(len(calls), 2)
        self.assertEqual(calls[0][0], "telemetry.event")
        self.assertEqual(calls[0][1]["source"], "linux-gtk4")
        self.assertEqual(calls[1][1]["kind"], "ui_error")

        orig_hook = sys.excepthook
        try:
            with tempfile.TemporaryDirectory() as tmp:
                logs_dir = Path(tmp) / "logs"
                sys.excepthook = lambda *_args: None
                hook = install_crash_hook(tracker, logs_dir)
                try:
                    raise RuntimeError("simulated gtk crash")
                except RuntimeError as exc:
                    hook(type(exc), exc, exc.__traceback__)
                crash_log = logs_dir / "linux-gui-crashes.log"
                self.assertTrue(crash_log.exists())
                self.assertIn("simulated gtk crash", crash_log.read_text(encoding="utf-8"))
                self.assertEqual(calls[-1][1]["kind"], "crash")
        finally:
            sys.excepthook = orig_hook


if __name__ == "__main__":
    unittest.main()
