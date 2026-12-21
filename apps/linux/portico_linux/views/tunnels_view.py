"""Listening-port discovery and loopback SSH tunnel workbench."""

from __future__ import annotations

from typing import Any, Callable

import gi

gi.require_version("Gtk", "4.0")
gi.require_version("Adw", "1")
from gi.repository import Adw, Gtk  # type: ignore[import-untyped]

from portico_linux.daemon import DaemonClient


class TunnelsView(Gtk.ScrolledWindow):
    """Discover listening remote ports and manage daemon-owned 127.0.0.1 tunnels."""

    def __init__(
        self,
        client: DaemonClient,
        on_toast: Callable[[str], None],
    ) -> None:
        super().__init__()
        self.set_vexpand(True)
        self._client = client
        self._on_toast = on_toast
        self._host: dict[str, Any] | None = None
        self._tunnels: list[dict[str, Any]] = []
        self._ports: list[dict[str, Any]] = []

        clamp = Adw.Clamp(maximum_size=920)
        clamp.set_margin_top(14)
        clamp.set_margin_bottom(24)
        clamp.set_margin_start(16)
        clamp.set_margin_end(16)

        self._root = Gtk.Box(orientation=Gtk.Orientation.VERTICAL, spacing=16)
        clamp.set_child(self._root)
        self.set_child(clamp)
        self._rebuild()

    def set_host(self, host: dict[str, Any] | None) -> None:
        changed = (self._host or {}).get("id") != (host or {}).get("id")
        self._host = host
        if changed:
            self._ports = []
        self._rebuild()
        if host:
            self.refresh()

    def refresh(self) -> None:
        self._client.call_async(
            "ai.tunnel_list",
            {},
            on_success=self._on_tunnels_loaded,
            on_error=lambda _e: None,
        )
        if self._host:
            self._client.call_async(
                "host.listening_ports",
                {"host": self._host["id"]},
                on_success=self._on_ports_loaded,
                on_error=lambda err: self._on_toast(f"Port scan failed: {err}"),
            )

    def _on_tunnels_loaded(self, data: list[dict[str, Any]]) -> None:
        self._tunnels = data or []
        self._rebuild()

    def _on_ports_loaded(self, data: list[dict[str, Any]]) -> None:
        self._ports = data or []
        self._rebuild()

    def _clear(self) -> None:
        while True:
            child = self._root.get_first_child()
            if child is None:
                break
            self._root.remove(child)

    def _rebuild(self) -> None:
        self._clear()

        # Quick manual forward bar
        if self._host:
            manual_group = Adw.PreferencesGroup(
                title="Open Loopback Tunnel",
                description="Forwards 127.0.0.1:<local> -> remote 127.0.0.1:<port> via porticod.",
            )
            box = Gtk.Box(orientation=Gtk.Orientation.HORIZONTAL, spacing=8)
            box.set_margin_top(6)
            self._port_entry = Gtk.Entry(placeholder_text="Remote port (e.g. 8080)")
            self._port_entry.set_input_purpose(Gtk.InputPurpose.DIGITS)
            self._port_entry.set_hexpand(True)
            box.append(self._port_entry)

            btn_open = Gtk.Button(label="Forward Port")
            btn_open.add_css_class("suggested-action")
            btn_open.connect("clicked", lambda _b: self._open_manual_port())
            box.append(btn_open)

            btn_scan = Gtk.Button(icon_name="view-refresh-symbolic")
            btn_scan.set_tooltip_text("Refresh Listening Ports & Tunnels")
            btn_scan.connect("clicked", lambda _b: self.refresh())
            box.append(btn_scan)

            manual_group.add(box)
            self._root.append(manual_group)

        # Active tunnels
        active_group = Adw.PreferencesGroup(title=f"Active Tunnels ({len(self._tunnels)})")
        if not self._tunnels:
            active_group.add(
                Adw.ActionRow(
                    title="No active tunnels",
                    subtitle="Forward a remote port above or from the discovered services list below.",
                )
            )
        else:
            for t in self._tunnels:
                local_addr = f"127.0.0.1:{t.get('local_port')}"
                remote_addr = f"{t.get('host_name', '')} -> {t.get('remote_host', '127.0.0.1')}:{t.get('remote_port')}"
                row = Adw.ActionRow(title=local_addr, subtitle=remote_addr)
                btn_close = Gtk.Button(label="Close")
                btn_close.add_css_class("destructive-action")
                btn_close.add_css_class("flat")
                btn_close.set_valign(Gtk.Align.CENTER)
                tid = t.get("id", "")
                btn_close.connect("clicked", lambda _b, x=tid: self._close_tunnel(x))
                row.add_suffix(btn_close)
                active_group.add(row)
        self._root.append(active_group)

        # Discovered listening ports
        if self._host:
            ports_group = Adw.PreferencesGroup(
                title=f"Listening Ports on {self._host.get('name')} ({len(self._ports)})"
            )
            if not self._ports:
                ports_group.add(
                    Adw.ActionRow(
                        title="No listening TCP services discovered yet",
                        subtitle="Click Refresh to run `ss -tlnp` over Portico's warm SSH pool.",
                    )
                )
            else:
                for p in self._ports[:40]:
                    port_num = p.get("port", 0)
                    proc = p.get("process") or p.get("container") or "service"
                    addr = p.get("bind_address") or "127.0.0.1"
                    row = Adw.ActionRow(
                        title=f":{port_num}  ({proc})",
                        subtitle=f"Bind {addr} · {p.get('protocol', 'tcp')}",
                    )
                    btn_fwd = Gtk.Button(label="Forward")
                    btn_fwd.set_valign(Gtk.Align.CENTER)
                    btn_fwd.connect("clicked", lambda _b, pn=port_num: self._open_tunnel(pn))
                    row.add_suffix(btn_fwd)
                    ports_group.add(row)
            self._root.append(ports_group)

    def _open_manual_port(self) -> None:
        raw = self._port_entry.get_text().strip()
        if not raw.isdigit():
            self._on_toast("Enter a valid numeric port")
            return
        self._open_tunnel(int(raw))
        self._port_entry.set_text("")

    def _open_tunnel(self, remote_port: int) -> None:
        if not self._host:
            return
        self._client.call_async(
            "ai.tunnel_open",
            {
                "host": self._host["id"],
                "remote_port": remote_port,
                "remote_host": "127.0.0.1",
                "ttl_secs": 3600,
            },
            on_success=lambda res: (
                self._on_toast(f"Tunnel ready: 127.0.0.1:{res.get('local_port')} -> :{remote_port}"),
                self.refresh(),
            ),
            on_error=lambda err: self._on_toast(f"Failed to open tunnel: {err}"),
        )

    def _close_tunnel(self, tunnel_id: str) -> None:
        self._client.call_async(
            "ai.tunnel_close",
            {"id": tunnel_id},
            on_success=lambda _r: (self._on_toast("Tunnel closed"), self.refresh()),
            on_error=lambda err: self._on_toast(f"Close failed: {err}"),
        )
