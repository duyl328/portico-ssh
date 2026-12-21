"""Searchable grouped host sidebar following GNOME / Libadwaita HIG."""

from __future__ import annotations

from collections import defaultdict
from typing import Any, Callable

import gi

gi.require_version("Gtk", "4.0")
gi.require_version("Adw", "1")
from gi.repository import Adw, Gtk, Pango  # type: ignore[import-untyped]

from portico_linux.models import (
    host_display_group,
    host_matches_query,
    os_symbolic_icon,
    primary_endpoint_label,
    rtt_badge_css_class,
)


class HostSidebarView(Gtk.Box):
    """Left navigation pane showing searchable, grouped hosts with live health badges."""

    def __init__(
        self,
        on_select_host: Callable[[str], None],
        on_activate_host: Callable[[str], None],
        on_add_host: Callable[[], None],
        on_import_ssh: Callable[[], None],
    ) -> None:
        super().__init__(orientation=Gtk.Orientation.VERTICAL, spacing=0)
        self._on_select_host = on_select_host
        self._on_activate_host = on_activate_host
        self._hosts: list[dict[str, Any]] = []
        self._snapshots: dict[str, dict[str, Any]] = {}
        self._selected_id: str | None = None
        self._suppress_select = False

        # Search bar
        search_box = Gtk.Box(orientation=Gtk.Orientation.HORIZONTAL, spacing=6)
        search_box.set_margin_top(8)
        search_box.set_margin_bottom(8)
        search_box.set_margin_start(10)
        search_box.set_margin_end(10)

        self._search = Gtk.SearchEntry()
        self._search.set_placeholder_text("Filter hosts (Ctrl+K)…")
        self._search.set_hexpand(True)
        self._search.connect("search-changed", lambda _e: self._rebuild_list())
        search_box.append(self._search)
        self.append(search_box)

        # Scrollable host list
        self._scrolled = Gtk.ScrolledWindow()
        self._scrolled.set_policy(Gtk.PolicyType.NEVER, Gtk.PolicyType.AUTOMATIC)
        self._scrolled.set_vexpand(True)

        self._list = Gtk.ListBox()
        self._list.add_css_class("navigation-sidebar")
        self._list.set_selection_mode(Gtk.SelectionMode.SINGLE)
        self._list.connect("row-selected", self._handle_row_selected)
        self._list.connect("row-activated", self._handle_row_activated)
        self._scrolled.set_child(self._list)
        self.append(self._scrolled)

        # Empty state when no hosts exist
        self._empty = Adw.StatusPage()
        self._empty.set_icon_name("network-server-symbolic")
        self._empty.set_title("No Hosts Yet")
        self._empty.set_description("Import ~/.ssh/config or add a host manually.")
        self._empty.set_vexpand(True)
        empty_actions = Gtk.Box(orientation=Gtk.Orientation.VERTICAL, spacing=8)
        empty_actions.set_halign(Gtk.Align.CENTER)
        btn_import = Gtk.Button(label="Import ~/.ssh/config")
        btn_import.add_css_class("suggested-action")
        btn_import.add_css_class("pill")
        btn_import.connect("clicked", lambda _b: on_import_ssh())
        btn_add = Gtk.Button(label="Add Host")
        btn_add.add_css_class("pill")
        btn_add.connect("clicked", lambda _b: on_add_host())
        empty_actions.append(btn_import)
        empty_actions.append(btn_add)
        self._empty.set_child(empty_actions)
        self._empty.set_visible(False)
        self.append(self._empty)

        # Bottom summary strip
        sep = Gtk.Separator(orientation=Gtk.Orientation.HORIZONTAL)
        self.append(sep)
        footer = Gtk.Box(orientation=Gtk.Orientation.HORIZONTAL, spacing=8)
        footer.set_margin_top(6)
        footer.set_margin_bottom(6)
        footer.set_margin_start(12)
        footer.set_margin_end(12)

        self._summary_label = Gtk.Label(label="0 hosts")
        self._summary_label.add_css_class("dim-label")
        self._summary_label.add_css_class("portico-mono")
        self._summary_label.set_halign(Gtk.Align.START)
        self._summary_label.set_hexpand(True)
        footer.append(self._summary_label)

        self._vault_badge = Gtk.Label(label="")
        self._vault_badge.add_css_class("portico-pill")
        self._vault_badge.set_visible(False)
        footer.append(self._vault_badge)
        self.append(footer)

    def focus_search(self) -> None:
        self._search.grab_focus()

    def set_vault_status(self, initialized: bool, unlocked: bool) -> None:
        for cls in ("portico-pill-ok", "portico-pill-warn", "dim-label"):
            self._vault_badge.remove_css_class(cls)
        if not initialized:
            self._vault_badge.set_visible(False)
            return
        self._vault_badge.set_visible(True)
        if unlocked:
            self._vault_badge.set_label("Vault Open")
            self._vault_badge.add_css_class("portico-pill-ok")
        else:
            self._vault_badge.set_label("Vault Locked")
            self._vault_badge.add_css_class("portico-pill-warn")

    def update_data(
        self,
        hosts: list[dict[str, Any]],
        snapshots: dict[str, dict[str, Any]],
        selected_id: str | None,
    ) -> None:
        self._hosts = list(hosts)
        self._snapshots = dict(snapshots)
        self._selected_id = selected_id
        self._rebuild_list()

    def _rebuild_list(self) -> None:
        self._suppress_select = True
        try:
            while True:
                row = self._list.get_first_child()
                if row is None:
                    break
                self._list.remove(row)

            query = self._search.get_text()
            visible = [h for h in self._hosts if host_matches_query(h, query)]

            has_hosts = len(self._hosts) > 0
            self._scrolled.set_visible(has_hosts)
            self._empty.set_visible(not has_hosts)

            online_count = sum(
                1 for h in self._hosts if (self._snapshots.get(h["id"]) or {}).get("reachable")
            )
            self._summary_label.set_label(f"{online_count}/{len(self._hosts)} online")

            grouped: dict[str, list[dict[str, Any]]] = defaultdict(list)
            for host in visible:
                grouped[host_display_group(host)].append(host)

            selected_row: Gtk.ListBoxRow | None = None
            for group_name in sorted(grouped.keys(), key=str.lower):
                if len(grouped) > 1 or group_name != "Hosts":
                    header_row = Gtk.ListBoxRow()
                    header_row.set_selectable(False)
                    header_row.set_activatable(False)
                    lbl = Gtk.Label(label=group_name.upper())
                    lbl.add_css_class("portico-sidebar-group")
                    lbl.set_halign(Gtk.Align.START)
                    header_row.set_child(lbl)
                    self._list.append(header_row)

                for host in sorted(grouped[group_name], key=lambda h: (h.get("name") or "").lower()):
                    row = self._build_host_row(host)
                    self._list.append(row)
                    if host["id"] == self._selected_id:
                        selected_row = row

            if selected_row is not None:
                self._list.select_row(selected_row)
        finally:
            self._suppress_select = False

    def _build_host_row(self, host: dict[str, Any]) -> Gtk.ListBoxRow:
        row = Gtk.ListBoxRow()
        row._host_id = host["id"]  # type: ignore[attr-defined]
        snap = self._snapshots.get(host["id"])

        outer = Gtk.Box(orientation=Gtk.Orientation.HORIZONTAL, spacing=10)
        outer.set_margin_top(7)
        outer.set_margin_bottom(7)
        outer.set_margin_start(6)
        outer.set_margin_end(6)

        # Status dot
        dot = Gtk.Box()
        dot.add_css_class("portico-status-dot")
        dot.set_valign(Gtk.Align.CENTER)
        if snap is None:
            dot.add_css_class("portico-dot-unknown")
        elif snap.get("reachable"):
            dot.add_css_class("portico-dot-online")
        else:
            dot.add_css_class("portico-dot-offline")
        outer.append(dot)

        # OS icon
        os_name = ((snap or {}).get("system_info") or {}).get("os_name") or (
            (host.get("profile") or {}).get("os_hint")
        )
        icon = Gtk.Image.new_from_icon_name(os_symbolic_icon(os_name))
        icon.set_pixel_size(16)
        icon.set_opacity(0.78)
        outer.append(icon)

        # Name + subtitle
        text_box = Gtk.Box(orientation=Gtk.Orientation.VERTICAL, spacing=2)
        text_box.set_hexpand(True)

        name_lbl = Gtk.Label(label=host.get("name") or "Unnamed")
        name_lbl.set_halign(Gtk.Align.START)
        name_lbl.set_ellipsize(Pango.EllipsizeMode.END)
        name_lbl.add_css_class("heading")
        text_box.append(name_lbl)

        sub_text = f"{host.get('username', '')}@{primary_endpoint_label(host)}"
        if snap and snap.get("reachable") and snap.get("cpu_percent") is not None:
            gpu_list = snap.get("gpus") or []
            gpu_hint = f" · GPU {int(gpu_list[0].get('utilization_percent') or 0)}%" if gpu_list else ""
            sub_text = f"CPU {snap['cpu_percent']:.0f}%{gpu_hint}"
        elif snap and not snap.get("reachable"):
            sub_text = "Offline"

        sub_lbl = Gtk.Label(label=sub_text)
        sub_lbl.set_halign(Gtk.Align.START)
        sub_lbl.set_ellipsize(Pango.EllipsizeMode.END)
        sub_lbl.add_css_class("caption")
        sub_lbl.add_css_class("dim-label")
        sub_lbl.add_css_class("portico-mono")
        text_box.append(sub_lbl)
        outer.append(text_box)

        # RTT badge
        active_ep = (snap or {}).get("active_endpoint") or {}
        rtt = active_ep.get("rtt_ms")
        if snap and snap.get("reachable") and rtt is not None:
            pill = Gtk.Label(label=f"{rtt}ms")
            pill.add_css_class("portico-pill")
            pill.add_css_class(rtt_badge_css_class(rtt))
            pill.set_valign(Gtk.Align.CENTER)
            outer.append(pill)

        row.set_child(outer)
        return row

    def _handle_row_selected(self, _listbox: Gtk.ListBox, row: Gtk.ListBoxRow | None) -> None:
        if self._suppress_select or row is None:
            return
        host_id = getattr(row, "_host_id", None)
        if host_id:
            self._selected_id = host_id
            self._on_select_host(host_id)

    def _handle_row_activated(self, _listbox: Gtk.ListBox, row: Gtk.ListBoxRow) -> None:
        host_id = getattr(row, "_host_id", None)
        if host_id:
            self._on_activate_host(host_id)
