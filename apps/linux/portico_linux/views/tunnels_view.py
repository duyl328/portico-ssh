"""Listening-port discovery and full `-L` / `-R` / `-D` SOCKS5 persistent tunnel workbench."""

from __future__ import annotations

from typing import Any, Callable

import gi

gi.require_version("Gtk", "4.0")
gi.require_version("Adw", "1")
from gi.repository import Adw, Gdk, Gtk  # type: ignore[import-untyped]

from portico_linux.daemon import DaemonClient

RULE_MODES = [
    ("local", "Local (-L)"),
    ("remote", "Remote (-R)"),
    ("dynamic_socks5", "SOCKS5 Proxy (-D)"),
]


class TunnelsView(Gtk.ScrolledWindow):
    """Discover listening remote ports and manage persisted -L / -R / -D rules + AI tunnels."""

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
        self._rules: list[dict[str, Any]] = []
        self._ports: list[dict[str, Any]] = []

        clamp = Adw.Clamp(maximum_size=940)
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
            "tunnel.rule_list",
            {},
            on_success=self._on_rules_loaded,
            on_error=lambda _e: None,
        )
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

    def _on_rules_loaded(self, data: list[dict[str, Any]]) -> None:
        self._rules = data or []
        self._rebuild()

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

        # 1. Create Persistent Rule (-L / -R / -D SOCKS5)
        if self._host:
            create_group = Adw.PreferencesGroup(
                title="Create Port Forward / SOCKS5 Proxy Rule",
                description=(
                    f"Persisted in porticod (`tunnels.json`) for {self._host.get('name')}. "
                    "Supports Local (-L), Remote (-R), and Dynamic SOCKS5 (-D)."
                ),
            )
            btn_refresh = Gtk.Button(icon_name="view-refresh-symbolic")
            btn_refresh.add_css_class("flat")
            btn_refresh.set_tooltip_text("Refresh Rules, Tunnels & Listening Ports")
            btn_refresh.connect("clicked", lambda _b: self.refresh())
            create_group.set_header_suffix(btn_refresh)

            form_box = Gtk.Box(orientation=Gtk.Orientation.VERTICAL, spacing=8)
            form_box.set_margin_top(6)

            top_row = Gtk.Box(orientation=Gtk.Orientation.HORIZONTAL, spacing=8)
            self._kind_drop = Gtk.DropDown.new_from_strings([m[1] for m in RULE_MODES])
            self._kind_drop.set_selected(0)
            self._kind_drop.connect("notify::selected", self._on_kind_changed)
            top_row.append(self._kind_drop)

            self._local_port_entry = Gtk.Entry(placeholder_text="Local port (e.g. 8080 / 1080)")
            self._local_port_entry.set_input_purpose(Gtk.InputPurpose.DIGITS)
            self._local_port_entry.set_hexpand(True)
            top_row.append(self._local_port_entry)

            self._remote_port_entry = Gtk.Entry(placeholder_text="Remote port (e.g. 8080)")
            self._remote_port_entry.set_input_purpose(Gtk.InputPurpose.DIGITS)
            self._remote_port_entry.set_hexpand(True)
            top_row.append(self._remote_port_entry)

            btn_add = Gtk.Button(label="Save & Start")
            btn_add.add_css_class("suggested-action")
            btn_add.connect("clicked", lambda _b: self._create_rule())
            top_row.append(btn_add)
            form_box.append(top_row)

            opt_row = Gtk.Box(orientation=Gtk.Orientation.HORIZONTAL, spacing=12)
            self._label_entry = Gtk.Entry(placeholder_text="Optional label (e.g. Lab SOCKS5)")
            self._label_entry.set_hexpand(True)
            opt_row.append(self._label_entry)

            self._bind_lan_check = Gtk.CheckButton(label="Bind 0.0.0.0 (LAN)")
            opt_row.append(self._bind_lan_check)

            self._auto_start_check = Gtk.CheckButton(label="Auto-restore")
            self._auto_start_check.set_active(True)
            opt_row.append(self._auto_start_check)
            form_box.append(opt_row)

            create_group.add(form_box)
            self._root.append(create_group)

        # 2. Saved Persistent Rules (-L / -R / -D)
        rules_group = Adw.PreferencesGroup(
            title=f"Saved Port Forward Rules ({len(self._rules)})",
            description="Survive daemon restarts; click Start/Stop or copy `socks5h://` proxy URL.",
        )
        if not self._rules:
            rules_group.add(
                Adw.ActionRow(
                    title="No saved port-forwarding rules yet",
                    subtitle="Create a -L, -R, or -D SOCKS5 rule above or forward a discovered port below.",
                )
            )
        else:
            for item in self._rules:
                rule = item.get("rule") or {}
                rid = rule.get("id", "")
                active = bool(item.get("active"))
                kind = rule.get("kind", "local")
                flag = "-D" if kind == "dynamic_socks5" else ("-R" if kind == "remote" else "-L")
                label = rule.get("label") or f"{rule.get('host_name', '')} {flag}"
                access = item.get("access_url", "")
                conns = item.get("active_connections", 0)
                status_text = f"RUNNING ({conns} conn)" if active else "STOPPED"
                auto_txt = " · auto" if rule.get("auto_start") else ""
                row = Adw.ActionRow(
                    title=f"[{flag}] {label}",
                    subtitle=f"{status_text}{auto_txt} · {access}",
                )

                btn_copy = Gtk.Button(label="Copy")
                btn_copy.add_css_class("flat")
                btn_copy.set_valign(Gtk.Align.CENTER)
                copy_val = f"export ALL_PROXY={access}" if kind == "dynamic_socks5" else access
                btn_copy.connect("clicked", lambda _b, v=copy_val: self._copy_text(v))
                row.add_suffix(btn_copy)

                btn_toggle = Gtk.Button(label="Stop" if active else "Start")
                if not active:
                    btn_toggle.add_css_class("suggested-action")
                btn_toggle.set_valign(Gtk.Align.CENTER)
                btn_toggle.connect(
                    "clicked",
                    lambda _b, x=rid, running=active: self._toggle_rule(x, running),
                )
                row.add_suffix(btn_toggle)

                btn_del = Gtk.Button(icon_name="user-trash-symbolic")
                btn_del.add_css_class("flat")
                btn_del.add_css_class("destructive-action")
                btn_del.set_valign(Gtk.Align.CENTER)
                btn_del.connect("clicked", lambda _b, x=rid: self._remove_rule(x))
                row.add_suffix(btn_del)

                rules_group.add(row)
        self._root.append(rules_group)

        # 3. Ephemeral AI / Quick Loopback Tunnels
        if self._tunnels:
            active_group = Adw.PreferencesGroup(title=f"Ephemeral Loopback Tunnels ({len(self._tunnels)})")
            for t in self._tunnels:
                local_addr = f"127.0.0.1:{t.get('local_port')}"
                remote_addr = f"{t.get('host', '')} -> {t.get('remote_host', '127.0.0.1')}:{t.get('remote_port')}"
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

        # 4. Discovered Listening Ports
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
                    proc = p.get("process_name") or p.get("container_name") or p.get("service_hint") or "service"
                    addr = p.get("bind_address") or "127.0.0.1"
                    row = Adw.ActionRow(
                        title=f":{port_num}  ({proc})",
                        subtitle=f"Bind {addr}",
                    )
                    btn_fwd = Gtk.Button(label="Forward")
                    btn_fwd.set_valign(Gtk.Align.CENTER)
                    btn_fwd.connect("clicked", lambda _b, pn=port_num, lbl=proc: self._quick_save_local(pn, lbl))
                    row.add_suffix(btn_fwd)
                    ports_group.add(row)
            self._root.append(ports_group)

    def _on_kind_changed(self, drop: Gtk.DropDown, _pspec: Any) -> None:
        idx = drop.get_selected()
        kind = RULE_MODES[idx][0] if idx < len(RULE_MODES) else "local"
        is_socks = kind == "dynamic_socks5"
        self._remote_port_entry.set_sensitive(not is_socks)
        if is_socks:
            self._remote_port_entry.set_text("")
            if not self._local_port_entry.get_text().strip():
                self._local_port_entry.set_text("1080")

    def _create_rule(self) -> None:
        if not self._host:
            return
        idx = self._kind_drop.get_selected()
        kind = RULE_MODES[idx][0] if idx < len(RULE_MODES) else "local"
        raw_local = self._local_port_entry.get_text().strip()
        raw_remote = self._remote_port_entry.get_text().strip()
        if not raw_local.isdigit() or int(raw_local) <= 0:
            self._on_toast("Enter a valid local port (1–65535)")
            return
        local_port = int(raw_local)
        remote_port = 0
        if kind != "dynamic_socks5":
            if not raw_remote.isdigit() or int(raw_remote) <= 0:
                remote_port = local_port
            else:
                remote_port = int(raw_remote)

        bind_addr = "0.0.0.0" if self._bind_lan_check.get_active() else "127.0.0.1"
        label = self._label_entry.get_text().strip()
        auto_start = self._auto_start_check.get_active()

        self._client.call_async(
            "tunnel.rule_add",
            {
                "host": self._host["id"],
                "kind": kind,
                "label": label,
                "bind_address": bind_addr,
                "local_port": local_port,
                "remote_host": "127.0.0.1",
                "remote_port": remote_port,
                "auto_start": auto_start,
                "start_now": True,
            },
            on_success=lambda res: (
                self._on_toast(f"Started {res.get('access_url', '')}"),
                self.refresh(),
            ),
            on_error=lambda err: self._on_toast(f"Rule failed: {err}"),
            timeout=20.0,
        )

    def _quick_save_local(self, remote_port: int, proc_label: str) -> None:
        if not self._host:
            return
        self._client.call_async(
            "tunnel.rule_add",
            {
                "host": self._host["id"],
                "kind": "local",
                "label": f"{self._host.get('name')} · {proc_label} :{remote_port}",
                "bind_address": "127.0.0.1",
                "local_port": remote_port,
                "remote_host": "127.0.0.1",
                "remote_port": remote_port,
                "auto_start": True,
                "start_now": True,
            },
            on_success=lambda res: (
                self._on_toast(f"Forwarded -> {res.get('access_url', '')}"),
                self.refresh(),
            ),
            on_error=lambda err: self._on_toast(f"Forward failed: {err}"),
            timeout=20.0,
        )

    def _toggle_rule(self, rule_id: str, currently_active: bool) -> None:
        method = "tunnel.rule_stop" if currently_active else "tunnel.rule_start"
        self._client.call_async(
            method,
            {"id": rule_id},
            on_success=lambda res: (
                self._on_toast(
                    f"Stopped {res.get('rule', {}).get('label', '')}"
                    if currently_active
                    else f"Started {res.get('access_url', '')}"
                ),
                self.refresh(),
            ),
            on_error=lambda err: self._on_toast(f"Rule action failed: {err}"),
            timeout=20.0,
        )

    def _remove_rule(self, rule_id: str) -> None:
        self._client.call_async(
            "tunnel.rule_remove",
            {"id": rule_id},
            on_success=lambda _r: (self._on_toast("Deleted port forward rule"), self.refresh()),
            on_error=lambda err: self._on_toast(f"Delete failed: {err}"),
        )

    def _close_tunnel(self, tunnel_id: str) -> None:
        self._client.call_async(
            "ai.tunnel_close",
            {"id": tunnel_id},
            on_success=lambda _r: (self._on_toast("Tunnel closed"), self.refresh()),
            on_error=lambda err: self._on_toast(f"Close failed: {err}"),
        )

    def _copy_text(self, text: str) -> None:
        display = Gdk.Display.get_default()
        if display:
            display.get_clipboard().set(text)
            self._on_toast(f"Copied: {text}")
