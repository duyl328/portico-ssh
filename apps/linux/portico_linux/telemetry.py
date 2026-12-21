"""Client-side UI telemetry, crash hook, and 1-click diagnostic export for Linux GTK4 shell."""

from __future__ import annotations

import datetime
import os
import subprocess
import sys
import traceback
from pathlib import Path
from typing import Any, Callable


class TelemetryTracker:
    """Fire-and-forget UI telemetry reporter backed by local porticod `telemetry.event`."""

    def __init__(self, client: Any, source: str = "linux-gtk4") -> None:
        self._client = client
        self._source = source

    def track(
        self,
        kind: str,
        name: str | None = None,
        detail: str | None = None,
        duration_ms: int | None = None,
    ) -> None:
        params: dict[str, Any] = {
            "kind": kind,
            "source": self._source,
        }
        if name:
            params["name"] = name
        if detail:
            params["detail"] = str(detail)[:320]
        if duration_ms is not None:
            params["duration_ms"] = max(0, int(duration_ms))

        try:
            self._client.call_async(
                "telemetry.event",
                params,
                on_success=lambda _r: None,
                on_error=lambda _e: None,
                timeout=3.0,
            )
        except Exception:  # noqa: BLE001
            pass

    def track_error(self, name: str, detail: str) -> None:
        self.track(kind="ui_error", name=name, detail=detail)

    def track_crash(self, exc_type: type[BaseException], exc_val: BaseException, exc_tb: Any) -> str:
        summary = f"{exc_type.__name__}: {exc_val}"
        formatted = "".join(traceback.format_exception(exc_type, exc_val, exc_tb))
        self.track(kind="crash", name=exc_type.__name__, detail=summary)
        return formatted


def install_crash_hook(tracker: TelemetryTracker, logs_dir: Path) -> Callable[..., Any]:
    """Installs a sys.excepthook wrapper that logs uncaught exceptions locally & to porticod."""
    previous_hook = sys.excepthook

    def _hook(exc_type: type[BaseException], exc_val: BaseException, exc_tb: Any) -> None:
        formatted = tracker.track_crash(exc_type, exc_val, exc_tb)
        try:
            logs_dir.mkdir(parents=True, exist_ok=True)
            crash_file = logs_dir / "linux-gui-crashes.log"
            stamp = datetime.datetime.now(datetime.timezone.utc).isoformat()
            with crash_file.open("a", encoding="utf-8") as fh:
                fh.write(f"=== {stamp} ===\n{formatted}\n")
        except Exception:  # noqa: BLE001
            pass
        previous_hook(exc_type, exc_val, exc_tb)

    sys.excepthook = _hook
    return _hook


def export_diagnostic_bundle(
    client: Any,
    user_note: str | None = None,
    on_success: Callable[[dict[str, Any]], None] | None = None,
    on_error: Callable[[str], None] | None = None,
    open_folder: bool = True,
) -> None:
    """Exports a sanitized diagnostic bundle via porticod and optionally reveals it in file manager."""
    params: dict[str, Any] = {"days": 7}
    cleaned_note = (user_note or "").strip()
    if cleaned_note:
        params["user_note"] = cleaned_note

    def _done(res: dict[str, Any]) -> None:
        out_path = str((res or {}).get("output_path") or "")
        if open_folder and out_path:
            parent = str(Path(out_path).parent)
            if os.environ.get("DISPLAY") or os.environ.get("WAYLAND_DISPLAY"):
                try:
                    subprocess.Popen(
                        ["xdg-open", parent],
                        stdout=subprocess.DEVNULL,
                        stderr=subprocess.DEVNULL,
                    )
                except Exception:  # noqa: BLE001
                    pass
        if on_success:
            on_success(res)

    client.call_async(
        "telemetry.export_diag",
        params,
        on_success=_done,
        on_error=on_error or (lambda _e: None),
        timeout=15.0,
    )
