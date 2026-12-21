"""Local Unix-socket JSON-RPC client and porticod lifecycle manager for Linux."""

from __future__ import annotations

import hashlib
import json
import os
import shutil
import socket
import subprocess
import threading
import time
from pathlib import Path
from typing import Any, Callable


class DaemonError(RuntimeError):
    """Structured error returned by porticod or local IPC transport."""

    def __init__(self, message: str, code: str = "ipc_error") -> None:
        super().__init__(message)
        self.code = code
        self.message = message


def resolve_default_data_dir() -> Path:
    """Match Rust `directories::ProjectDirs::from("io", "portico", "portico")` on Linux."""
    override = os.environ.get("PORTICO_DATA_DIR")
    if override:
        return Path(override).expanduser()
    xdg_data = os.environ.get("XDG_DATA_HOME")
    base = Path(xdg_data).expanduser() if xdg_data else (Path.home() / ".local" / "share")
    return base / "portico"


def resolve_default_socket(data_dir: Path) -> str:
    """Match Rust `AppPaths::ipc_endpoint()` including Unix sun_path length guard."""
    override = os.environ.get("PORTICO_SOCKET")
    if override:
        return override
    direct = str(data_dir / "porticod.sock")
    if len(direct.encode("utf-8")) <= 96:
        return direct
    digest = hashlib.sha256(str(data_dir).encode("utf-8")).hexdigest()[:12]
    user = "".join(c for c in os.environ.get("USER", str(os.getpid())) if c.isalnum())[:12]
    return f"/tmp/portico-{user}/d-{digest}.sock"


def find_daemon_binary() -> str | None:
    """Locate `porticod` across env override, repo workspace, ~/.local/bin, and PATH."""
    env_bin = os.environ.get("PORTICO_DAEMON_BIN")
    if env_bin and os.access(env_bin, os.X_OK):
        return env_bin

    here = Path(__file__).resolve()
    candidates = [
        here.parents[3] / "target" / "release" / "porticod",
        here.parents[3] / "target" / "debug" / "porticod",
        Path.cwd() / "target" / "release" / "porticod",
        Path.cwd() / "target" / "debug" / "porticod",
        Path.home() / ".local" / "bin" / "porticod",
        Path("/usr/local/bin/porticod"),
        Path("/usr/bin/porticod"),
    ]
    for path in candidates:
        if path.is_file() and os.access(path, os.X_OK):
            return str(path)

    return shutil.which("porticod")


class DaemonClient:
    """Thread-safe line-delimited JSON-RPC client over `porticod` Unix socket."""

    def __init__(
        self,
        data_dir: Path | None = None,
        socket_path: str | None = None,
        timeout_secs: float = 25.0,
    ) -> None:
        self.data_dir = data_dir or resolve_default_data_dir()
        self.socket_path = socket_path or resolve_default_socket(self.data_dir)
        self.timeout_secs = timeout_secs
        self._id_lock = threading.Lock()
        self._next_id = 1
        self._spawned_proc: subprocess.Popen[bytes] | None = None

    def _alloc_id(self) -> int:
        with self._id_lock:
            req_id = self._next_id
            self._next_id += 1
            return req_id

    def is_reachable(self) -> bool:
        try:
            self.call("daemon.status", {}, timeout=2.5)
            return True
        except Exception:
            return False

    def ensure_running(self, wait_secs: float = 5.0) -> dict[str, Any]:
        """Connect to running `porticod`, or spawn it locally if not yet running."""
        try:
            return self.call("daemon.status", {}, timeout=2.5)
        except Exception:
            pass

        binary = find_daemon_binary()
        if not binary:
            raise DaemonError(
                "Could not locate `porticod` binary. Build with `cargo build --release --workspace` "
                "or install to ~/.local/bin/porticod.",
                code="daemon_not_found",
            )

        self.data_dir.mkdir(parents=True, exist_ok=True)
        try:
            os.chmod(self.data_dir, 0o700)
        except OSError:
            pass

        sock_path = Path(self.socket_path)
        sock_path.parent.mkdir(parents=True, exist_ok=True)
        if sock_path.exists():
            try:
                sock_path.unlink()
            except OSError:
                pass

        self._spawned_proc = subprocess.Popen(
            [binary, "--data-dir", str(self.data_dir), "--socket", self.socket_path],
            stdout=subprocess.DEVNULL,
            stderr=subprocess.DEVNULL,
            start_new_session=True,
        )

        deadline = time.monotonic() + wait_secs
        last_err: Exception | None = None
        while time.monotonic() < deadline:
            try:
                return self.call("daemon.status", {}, timeout=1.5)
            except Exception as exc:
                last_err = exc
                time.sleep(0.12)

        raise DaemonError(
            f"Timed out waiting for porticod at {self.socket_path}: {last_err}",
            code="daemon_start_timeout",
        )

    def call(
        self,
        method: str,
        params: dict[str, Any] | None = None,
        timeout: float | None = None,
    ) -> Any:
        """Send one JSON-RPC request over AF_UNIX and return the parsed `result`."""
        req_id = self._alloc_id()
        payload = json.dumps(
            {"id": req_id, "method": method, "params": params or {}},
            separators=(",", ":"),
        ).encode("utf-8") + b"\n"

        sock = socket.socket(socket.AF_UNIX, socket.SOCK_STREAM)
        sock.settimeout(timeout if timeout is not None else self.timeout_secs)
        try:
            sock.connect(self.socket_path)
            sock.sendall(payload)
            chunks: list[bytes] = []
            while True:
                data = sock.recv(65536)
                if not data:
                    break
                chunks.append(data)
                if b"\n" in data:
                    break
        except OSError as exc:
            raise DaemonError(
                f"Cannot reach porticod at {self.socket_path}: {exc}",
                code="connect_failed",
            ) from exc
        finally:
            sock.close()

        raw = b"".join(chunks).split(b"\n", 1)[0].strip()
        if not raw:
            raise DaemonError(f"Empty response from porticod for '{method}'", code="empty_response")

        try:
            resp = json.loads(raw.decode("utf-8"))
        except json.JSONDecodeError as exc:
            raise DaemonError(f"Invalid JSON from porticod: {exc}", code="invalid_json") from exc

        if resp.get("error"):
            err = resp["error"]
            raise DaemonError(
                err.get("message", "Unknown daemon error"),
                code=err.get("code", "daemon_error"),
            )
        return resp.get("result")

    def call_async(
        self,
        method: str,
        params: dict[str, Any] | None,
        on_success: Callable[[Any], None],
        on_error: Callable[[Exception], None] | None = None,
        timeout: float | None = None,
        dispatcher: Callable[[Callable[..., Any], Any], Any] | None = None,
    ) -> threading.Thread:
        """Run an RPC call on a worker thread and deliver results on the UI thread."""
        dispatch = dispatcher or _default_glib_dispatch

        def _worker() -> None:
            try:
                res = self.call(method, params, timeout=timeout)
            except Exception as exc:  # noqa: BLE001
                if on_error is not None:
                    dispatch(on_error, exc)
                return
            dispatch(on_success, res)

        t = threading.Thread(target=_worker, name=f"portico-rpc-{method}", daemon=True)
        t.start()
        return t


def _default_glib_dispatch(cb: Callable[[Any], Any], arg: Any) -> None:
    try:
        from gi.repository import GLib  # type: ignore[import-untyped]

        GLib.idle_add(lambda: (cb(arg), False)[1])
    except Exception:
        cb(arg)
