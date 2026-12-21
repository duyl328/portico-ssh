"""Multi-host Fleet Status Grid view (Linux GTK4 counterpart to macOS StatusGridView)."""

from __future__ import annotations

from typing import Any, Callable

import gi

gi.require_version("Gtk", "4.0")
gi.require_version("Adw", "1")
from gi.repository import Adw, Gtk, Pango  # type: ignore[import-untyped]

from portico_linux.models import (
    format_bytes,
    host_display_group,
    os_symbolic_icon,
    primary_endpoint_label,
    rtt_badge_css_class,
)


class FleetGridView(Gtk.ScrolledWindow):
    """Responsive multi-host overview grid showing real-time CPU/Mem/GPU/Docker status."""

    def __init__(
        self,
        on_select_host: Callable[[str], None],
        on_open_terminal: Callable[[dict[str, Any]], None],
        on_probe_all: Callable[[], None],
        on_add_host: Callable[[], None],
    ) -> None:
        super().__init__()
        self.set_policy(Gtk.PolicyType.NEVER, Gtk.PolicyType.AUTOMATIC)
        self.set_vexpand(True)
        self.set_hexpand(True)

        self._on_select_host = on_select_host
        self._on_open_terminal = on_open_terminal
        self._on_probe_all = on_probe_all
        self._on_add_host = on_add_host
        self._hosts: list[dict[str, Any]] = []
        self._snapshots: dict[str, dict[str, Any]] = {}

        clamp = Adw.Clamp(maximum_size=1120)
        clamp.set_margin_top(16)
        clamp.set_margin_bottom(24)
        clamp.set_margin_start(16)
        clamp.set_margin_end(16)

        self._root = Gtk.Box(orientation=Gtk.Orientation.VERTICAL, spacing=16)
        clamp.set_child(self._root)
        self.set_child(clamp)
        self._rebuild()

    def update_data(
        self,
        hosts: list[dict[str, Any]],
        snapshots: dict[str, dict[str, Any]],
    ) -> None:
        self._hosts = list(hosts)
        self._snapshots = dict(snapshots)
        self._rebuild()

    def _clear(self) -> None:
        while True:
            child = self._root.get_first_child()
            if child is None:
                break
            self._root.remove(child)

    def _rebuild(self) -> None:
        self._clear()

        # Summary header bar
        hdr = Gtk.Box(orientation=Gtk.Orientation.HORIZONTAL, spacing=12)
        title_box = Gtk.Box(orientation=Gtk.Orientation.VERTICAL, spacing=2, hexpand=True)
        title = Gtk.Label(label="Fleet Overview", halign=Gtk.Align.START)
        title.add_css_class("title-2")
        online = sum(1 for h in self._hosts if (self._snapshots.get(h["id"]) or {}).get("reachable"))
        gpu_count = sum(len((self._snapshots.get(h["id"]) or {}).get("gpus") or []) for h in self._hosts)
        ct_count = sum(
            sum(
                1
                for c in ((self._snapshots.get(h["id"]) or {}).get("containers") or [])
                if (c.get("state") or "").lower() == "running"
            )
            for h in self._hosts
        )
        sub = Gtk.Label(
            label=f"{online}/{len(self._hosts)} hosts online · {gpu_count} GPU(s) · {ct_count} running container(s)",
            halign=Gtk.Align.START,
        )
        sub.add_css_class("dim-label")
        sub.add_css_class("portico-mono")
        title_box.append(title)
        title_box.append(sub)
        hdr.append(title_box)

        btn_probe = Gtk.Button()
        btn_probe.set_child(Adw.ButtonContent(icon_name="view-refresh-symbolic", label="Probe All"))
        btn_probe.add_css_class("suggested-action")
        btn_probe.set_valign(Gtk.Align.CENTER)
        btn_probe.connect("clicked", lambda _b: self._on_probe_all())
        hdr.append(btn_probe)
        self._root.append(hdr)

        if not self._hosts:
            empty = Adw.StatusPage(
                icon_name="network-server-symbolic",
                title="No Managed Hosts",
                description="Add a host or import ~/.ssh/config to monitor your fleet.",
            )
            btn = Gtk.Button(label="Add Host")
            btn.add_css_class("suggested-action")
            btn.add_css_class("pill")
            btn.set_halign(Gtk.Align.CENTER)
            btn.connect("clicked", lambda _b: self._on_add_host())
            empty.set_child(btn)
            self._root.append(empty)
            return

        grid = Gtk.FlowBox()
        grid.set_selection_mode(Gtk.SelectionMode.NONE)
        grid.set_homogeneous(True)
        grid.set_min_children_per_line(1)
        grid.set_max_children_per_line(3)
        grid.set_row_spacing(12)
        grid.set_column_spacing(12)

        for host in sorted(self._hosts, key=lambda h: (host_display_group(h).lower(), (h.get("name") or "").lower())):
            grid.append(self._build_host_card(host))

        self._root.append(grid)

    def _build_host_card(self, host: dict[str, Any]) -> Gtk.Box:
        snap = self._snapshots.get(host["id"])
        reachable = bool((snap or {}).get("reachable"))
        sys_info = (snap or {}).get("system_info") or {}
        active_ep = (snap or {}).get("active_endpoint") or {}

        card = Gtk.Box(orientation=Gtk.Orientation.VERTICAL, spacing=10)
        card.add_css_class("portico-metric-card")

        # Card top row
        top = Gtk.Box(orientation=Gtk.Orientation.HORIZONTAL, spacing=8)
        dot = Gtk.Box()
        dot.add_css_class("portico-status-dot")
        dot.add_css_class(
            "portico-dot-online" if reachable else ("portico-dot-unknown" if snap is None else "portico-dot-offline")
        )
        dot.set_valign(Gtk.Align.CENTER)
        top.append(dot)

        icon = Gtk.Image.new_from_icon_name(os_symbolic_icon(sys_info.get("os_name")))
        icon.set_pixel_size(18)
        top.append(icon)

        name_lbl = Gtk.Label(
            label=host.get("name") or "Host",
            halign=Gtk.Align.START,
            hexpand=True,
            ellipsize=Pango.EllipsizeMode.END,
        )
        name_lbl.add_css_class("heading")
        top.append(name_lbl)

        rtt = active_ep.get("rtt_ms")
        pill = Gtk.Label()
        pill.add_css_class("portico-pill")
        if reachable and rtt is not None:
            pill.set_label(f"{rtt}ms")
            pill.add_css_class(rtt_badge_css_class(rtt))
        elif snap is None:
            pill.set_label("Idle")
            pill.add_css_class("dim-label")
        else:
            pill.set_label("Offline")
            pill.add_css_class("portico-pill-danger")
        top.append(pill)
        card.append(top)

        # Endpoint / OS subtitle
        meta = f"{host.get('username', '')}@{primary_endpoint_label(host)}"
        if sys_info.get("os_name"):
            meta += f" · {sys_info['os_name']}"
        meta_lbl = Gtk.Label(label=meta, halign=Gtk.Align.START, ellipsize=Pango.EllipsizeMode.END)
        meta_lbl.add_css_class("caption")
        meta_lbl.add_css_class("dim-label")
        meta_lbl.add_css_class("portico-mono")
        card.append(meta_lbl)

        # Compact bars (CPU + Mem + GPU)
        cpu = (snap or {}).get("cpu_percent")
        card.append(self._mini_meter("CPU", f"{cpu:.0f}%" if cpu is not None else "—", (cpu / 100.0) if cpu is not None else 0.0))

        mem = (snap or {}).get("memory") or {}
        mu, mt = mem.get("used_bytes"), mem.get("total_bytes")
        mf = (mu / mt) if (mu is not None and mt) else 0.0
        mem_txt = f"{format_bytes(mu)}/{format_bytes(mt)}" if mt else "—"
        card.append(self._mini_meter("MEM", mem_txt, mf))

        gpus = (snap or {}).get("gpus") or []
        if gpus:
            g0 = gpus[0]
            gu = g0.get("utilization_percent") or 0.0
            gt = g0.get("temperature_c")
            gtxt = f"{gu:.0f}%" + (f" · {gt:.0f}°C" if gt is not None else "")
            card.append(self._mini_meter("GPU", gtxt, gu / 100.0))

        # Action footer
        actions = Gtk.Box(orientation=Gtk.Orientation.HORIZONTAL, spacing=6)
        actions.set_margin_top(4)
        grp_lbl = Gtk.Label(label=host_display_group(host), halign=Gtk.Align.START, hexpand=True)
        grp_lbl.add_css_class("caption")
        grp_lbl.add_css_class("dim-label")
        actions.append(grp_lbl)

        btn_inspect = Gtk.Button(label="Inspect")
        btn_inspect.add_css_class("flat")
        btn_inspect.connect("clicked", lambda _b, hid=host["id"]: self._on_select_host(hid))
        actions.append(btn_inspect)

        btn_term = Gtk.Button(icon_name="utilities-terminal-symbolic")
        btn_term.set_tooltip_text("Connect Terminal")
        btn_term.connect("clicked", lambda _b, h=host: self._on_open_terminal(h))
        actions.append(btn_term)
        card.append(actions)

        return card

    def _mini_meter(self, label: str, value: str, frac: float) -> Gtk.Box:
        box = Gtk.Box(orientation=Gtk.Orientation.VERTICAL, spacing=3)
        row = Gtk.Box(orientation=Gtk.Orientation.HORIZONTAL, spacing=6)
        l = Gtk.Label(label=label, halign=Gtk.Align.START, hexpand=True)
        l.add_css_class("caption")
        l.add_css_class("dim-label")
        v = Gtk.Label(label=value, halign=Gtk.Align.END)
        v.add_css_class("caption")
        v.add_css_class("portico-mono")
        row.append(l)
        row.append(v)
        box.append(row)

        bar = Gtk.ProgressBar(fraction=max(0.0, min(1.0, frac)))
        bar.add_css_class("portico-bar")
        if frac >= 0.9:
            bar.add_css_class("portico-bar-danger")
        elif frac >= 0.75:
            bar.add_css_class("portico-bar-warn")
        box.append(bar)
        return box
