"""Docker container control plane view for the selected host."""

from __future__ import annotations

from typing import Any, Callable

import gi

gi.require_version("Gtk", "4.0")
gi.require_version("Adw", "1")
from gi.repository import Adw, Gtk  # type: ignore[import-untyped]

from portico_linux.daemon import DaemonClient


class ContainersView(Gtk.Box):
    """Searchable Docker container list with Start / Stop / Restart & Logs actions."""

    def __init__(
        self,
        client: DaemonClient,
        on_refresh_host: Callable[[], None],
        on_toast: Callable[[str], None],
    ) -> None:
        super().__init__(orientation=Gtk.Orientation.VERTICAL, spacing=0)
        self._client = client
        self._on_refresh_host = on_refresh_host
        self._on_toast = on_toast
        self._host: dict[str, Any] | None = None
        self._snapshot: dict[str, Any] | None = None

        # Filter toolbar
        toolbar = Gtk.Box(orientation=Gtk.Orientation.HORIZONTAL, spacing=8)
        toolbar.set_margin_top(10)
        toolbar.set_margin_bottom(10)
        toolbar.set_margin_start(14)
        toolbar.set_margin_end(14)

        self._search = Gtk.SearchEntry()
        self._search.set_placeholder_text("Filter containers by name or image…")
        self._search.set_hexpand(True)
        self._search.connect("search-changed", lambda _e: self._rebuild())
        toolbar.append(self._search)

        btn_refresh = Gtk.Button(label="Refresh")
        btn_refresh.set_icon_name("view-refresh-symbolic")
        btn_refresh.connect("clicked", lambda _b: self._on_refresh_host())
        toolbar.append(btn_refresh)
        self.append(toolbar)
        self.append(Gtk.Separator(orientation=Gtk.Orientation.HORIZONTAL))

        scrolled = Gtk.ScrolledWindow()
        scrolled.set_vexpand(True)
        clamp = Adw.Clamp()
        clamp.set_maximum_size(940)
        clamp.set_margin_top(14)
        clamp.set_margin_bottom(20)
        clamp.set_margin_start(16)
        clamp.set_margin_end(16)

        self._body = Gtk.Box(orientation=Gtk.Orientation.VERTICAL, spacing=12)
        clamp.set_child(self._body)
        scrolled.set_child(clamp)
        self.append(scrolled)

    def set_data(self, host: dict[str, Any] | None, snapshot: dict[str, Any] | None) -> None:
        self._host = host
        self._snapshot = snapshot
        self._rebuild()

    def _clear(self) -> None:
        while True:
            child = self._body.get_first_child()
            if child is None:
                break
            self._body.remove(child)

    def _rebuild(self) -> None:
        self._clear()
        if not self._host:
            status = Adw.StatusPage(
                icon_name="application-x-addon-symbolic",
                title="No Host Selected",
            )
            self._body.append(status)
            return

        docker_err = (self._snapshot or {}).get("docker_error")
        containers = (self._snapshot or {}).get("containers") or []
        needle = self._search.get_text().strip().lower()
        filtered = [
            c for c in containers
            if not needle
            or needle in (c.get("name") or "").lower()
            or needle in (c.get("image") or "").lower()
            or needle in (c.get("state") or "").lower()
        ]

        if docker_err and not containers:
            status = Adw.StatusPage(
                icon_name="dialog-information-symbolic",
                title="Docker Unavailable",
                description=docker_err,
            )
            self._body.append(status)
            return

        if not filtered:
            status = Adw.StatusPage(
                icon_name="application-x-addon-symbolic",
                title="No Matching Containers",
                description="Click Refresh to fetch the latest Docker container snapshot.",
            )
            self._body.append(status)
            return

        group = Adw.PreferencesGroup(
            title=f"Containers ({len(filtered)})",
            description=f"Host: {self._host.get('name')}",
        )

        for container in filtered:
            state = (container.get("state") or "unknown").lower()
            is_running = state == "running"
            cid = container.get("id") or container.get("name") or ""
            cname = container.get("name") or cid

            sub_parts = [container.get("image") or "—"]
            if container.get("status"):
                sub_parts.append(container["status"])
            if container.get("cpu_percent") is not None:
                sub_parts.append(f"CPU {container['cpu_percent']:.1f}%")
            if container.get("memory_usage"):
                sub_parts.append(container["memory_usage"])

            row = Adw.ActionRow(title=cname, subtitle=" · ".join(sub_parts))

            pill = Gtk.Label(label=state.upper())
            pill.add_css_class("portico-pill")
            pill.add_css_class("portico-pill-ok" if is_running else "portico-pill-warn")
            pill.set_valign(Gtk.Align.CENTER)
            row.add_suffix(pill)

            if is_running:
                btn_restart = Gtk.Button(icon_name="view-refresh-symbolic")
                btn_restart.add_css_class("flat")
                btn_restart.set_tooltip_text("Restart Container")
                btn_restart.set_valign(Gtk.Align.CENTER)
                btn_restart.connect("clicked", lambda _b, c=cid, n=cname: self._run_action(c, n, "restart"))
                row.add_suffix(btn_restart)

                btn_stop = Gtk.Button(icon_name="media-playback-stop-symbolic")
                btn_stop.add_css_class("flat")
                btn_stop.set_tooltip_text("Stop Container")
                btn_stop.set_valign(Gtk.Align.CENTER)
                btn_stop.connect("clicked", lambda _b, c=cid, n=cname: self._run_action(c, n, "stop"))
                row.add_suffix(btn_stop)
            else:
                btn_start = Gtk.Button(icon_name="media-playback-start-symbolic")
                btn_start.add_css_class("flat")
                btn_start.set_tooltip_text("Start Container")
                btn_start.set_valign(Gtk.Align.CENTER)
                btn_start.connect("clicked", lambda _b, c=cid, n=cname: self._run_action(c, n, "start"))
                row.add_suffix(btn_start)

            btn_inspect = Gtk.Button(icon_name="dialog-information-symbolic")
            btn_inspect.add_css_class("flat")
            btn_inspect.set_tooltip_text("Inspect Container Details")
            btn_inspect.set_valign(Gtk.Align.CENTER)
            btn_inspect.connect("clicked", lambda _b, c=cid, n=cname: self._inspect_container(c, n))
            row.add_suffix(btn_inspect)

            btn_logs = Gtk.Button(icon_name="utilities-terminal-symbolic")
            btn_logs.add_css_class("flat")
            btn_logs.set_tooltip_text("Open Live Logs in Terminal")
            btn_logs.set_valign(Gtk.Align.CENTER)
            btn_logs.connect("clicked", lambda _b, c=cname: self._open_logs(c))
            row.add_suffix(btn_logs)

            group.add(row)

        self._body.append(group)

    def _run_action(self, container_id: str, name: str, action: str) -> None:
        if not self._host:
            return
        self._on_toast(f"Docker {action}: {name}…")
        self._client.call_async(
            "docker.action",
            {"host": self._host["id"], "container": container_id, "action": action},
            on_success=lambda _r: (
                self._on_toast(f"Container {name}: {action} completed"),
                self._on_refresh_host(),
            ),
            on_error=lambda err: self._on_toast(f"Docker {action} failed: {err}"),
            timeout=30.0,
        )

    def _inspect_container(self, container_id: str, name: str) -> None:
        if not self._host:
            return
        self._client.call_async(
            "docker.inspect",
            {"host": self._host["id"], "container": container_id},
            on_success=lambda detail: self._show_inspect_dialog(name, detail),
            on_error=lambda err: self._on_toast(f"Inspect failed: {err}"),
        )

    def _show_inspect_dialog(self, name: str, detail: dict[str, Any]) -> None:
        dlg = Adw.Dialog(title=f"Container — {name}")
        dlg.set_content_width(520)
        dlg.set_content_height(460)
        tv = Adw.ToolbarView()
        tv.add_top_bar(Adw.HeaderBar())
        page = Adw.PreferencesPage()

        grp = Adw.PreferencesGroup(title="Runtime Info")
        for label, key in [
            ("Image", "image"),
            ("Status", "status"),
            ("Restart Policy", "restart_policy"),
            ("Network Mode", "network_mode"),
            ("Size", "size_display"),
            ("GPU VRAM", "gpu_vram_display"),
        ]:
            val = detail.get(key)
            if val:
                grp.add(Adw.ActionRow(title=label, subtitle=str(val)))
        page.add(grp)

        ports = detail.get("ports") or []
        if ports:
            pgrp = Adw.PreferencesGroup(title=f"Ports ({len(ports)})")
            for p in ports[:15]:
                pgrp.add(Adw.ActionRow(title=str(p)))
            page.add(pgrp)

        mounts = detail.get("mounts") or []
        if mounts:
            mgrp = Adw.PreferencesGroup(title=f"Mounts ({len(mounts)})")
            for m in mounts[:15]:
                mgrp.add(Adw.ActionRow(title=str(m)))
            page.add(mgrp)

        tv.set_content(page)
        dlg.set_child(tv)
        root = self.get_root()
        dlg.present(root if isinstance(root, Gtk.Widget) else None)

    def _open_logs(self, container_name: str) -> None:
        if not self._host:
            return
        self._client.call_async(
            "host.launch_terminal",
            {
                "host": self._host["id"],
                "terminal": "auto",
                "remote_command": f"docker logs --tail 200 -f {container_name}",
            },
            on_success=lambda res: self._on_toast(
                f"Opened logs for {container_name} in {res.get('terminal_used', 'terminal')}"
            ),
            on_error=lambda err: self._on_toast(f"Could not open logs: {err}"),
        )
