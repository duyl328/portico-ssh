"""Lightweight local-edit watcher for Linux: auto-syncs edited remote files back via porticod."""

from __future__ import annotations

import os
import posixpath
from dataclasses import dataclass
from pathlib import Path
from typing import Callable

from portico_linux.daemon import DaemonClient


@dataclass
class WatchedEdit:
    host_id: str
    host_name: str
    remote_path: str
    local_path: Path
    last_mtime_ns: int
    last_size: int


class LocalEditWatcher:
    """Watches locally opened remote files and silently uploads changes on save."""

    def __init__(
        self,
        client: DaemonClient,
        on_toast: Callable[[str], None],
    ) -> None:
        self._client = client
        self._on_toast = on_toast
        self._watched: dict[Path, WatchedEdit] = {}

    def track(self, host_id: str, host_name: str, remote_path: str, local_path: Path) -> None:
        try:
            st = local_path.stat()
            mtime_ns = st.st_mtime_ns
            size = st.st_size
        except OSError:
            mtime_ns = 0
            size = 0
        self._watched[local_path] = WatchedEdit(
            host_id=host_id,
            host_name=host_name,
            remote_path=remote_path,
            local_path=local_path,
            last_mtime_ns=mtime_ns,
            last_size=size,
        )

    def tracked_count(self) -> int:
        return len(self._watched)

    def poll_once(self) -> list[WatchedEdit]:
        """Check all tracked files; upload any whose mtime/size changed and return synced items."""
        synced: list[WatchedEdit] = []
        dead: list[Path] = []
        for path, item in list(self._watched.items()):
            if not path.exists():
                dead.append(path)
                continue
            try:
                st = path.stat()
            except OSError:
                continue
            if st.st_mtime_ns != item.last_mtime_ns or st.st_size != item.last_size:
                item.last_mtime_ns = st.st_mtime_ns
                item.last_size = st.st_size
                remote_dir = posixpath.dirname(item.remote_path) or "/"
                self._client.call_async(
                    "transfer.upload",
                    {
                        "host": item.host_id,
                        "local_path": str(path),
                        "remote_dir": remote_dir,
                        "conflict_policy": "overwrite",
                    },
                    on_success=lambda _r, n=os.path.basename(item.remote_path), h=item.host_name: self._on_toast(
                        f"Auto-synced {n} -> {h}"
                    ),
                    on_error=lambda err, n=os.path.basename(item.remote_path): self._on_toast(
                        f"Auto-sync failed for {n}: {err}"
                    ),
                )
                synced.append(item)
        for p in dead:
            self._watched.pop(p, None)
        return synced
