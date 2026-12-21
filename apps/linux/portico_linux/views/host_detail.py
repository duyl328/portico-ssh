"""Host Overview & Live Telemetry view (CPU, Memory, Disks, GPU, Endpoints, Profile)."""

from __future__ import annotations

from typing import Any, Callable

import gi

gi.require_version("Gtk", "4.0")
gi.require_version("Adw", "1")
from gi.repository import Adw, Gtk, Pango  # type: ignore[import-untyped]

from portico_linux.models import (
    auth_display_label,
    filter_host_services,
    format_bytes,
    format_uptime,
    os_symbolic_icon,
    primary_endpoint_label,
    rtt_badge_css_class,
    service_state_badge,
)


class HostDetailView(Gtk.ScrolledWindow):
    """Adaptive GNOME HIG dashboard for the currently selected host."""

    def __init__(
        self,
        on_open_terminal: Callable[[dict[str, Any]], None],
        on_refresh_host: Callable[[dict[str, Any]], None],
        on_probe_endpoints: Callable[[dict[str, Any]], None],
        on_edit_host: Callable[[dict[str, Any]], None],
        on_delete_host: Callable[[dict[str, Any]], None],
        on_open_files: Callable[[dict[str, Any]], None],
        on_open_auth: Callable[[dict[str, Any]], None] | None = None,
        on_lock_endpoint: Callable[[dict[str, Any], str | None], None] | None = None,
        on_refresh_services: Callable[[dict[str, Any]], None] | None = None,
    ) -> None:
        super().__init__()
        self.set_policy(Gtk.PolicyType.NEVER, Gtk.PolicyType.AUTOMATIC)
        self.set_vexpand(True)
        self.set_hexpand(True)

        self._on_open_terminal = on_open_terminal
        self._on_refresh_host = on_refresh_host
        self._on_probe_endpoints = on_probe_endpoints
        self._on_edit_host = on_edit_host
        self._on_delete_host = on_delete_host
        self._on_open_files = on_open_files
        self._on_open_auth = on_open_auth
        self._on_lock_endpoint = on_lock_endpoint
        self._on_refresh_services = on_refresh_services
        self._host: dict[str, Any] | None = None
        self._snapshot: dict[str, Any] | None = None
        self._services_by_host: dict[str, dict[str, Any]] = {}
        self._services_loading: set[str] = set()
        self._services_errors: dict[str, str] = {}
        self._services_mode: str = "active"
        self._services_include_system: bool = False

        self._clamp = Adw.Clamp()
        self._clamp.set_maximum_size(980)
        self._clamp.set_tightening_threshold(640)
        self._clamp.set_margin_top(16)
        self._clamp.set_margin_bottom(24)
        self._clamp.set_margin_start(16)
        self._clamp.set_margin_end(16)

        self._root = Gtk.Box(orientation=Gtk.Orientation.VERTICAL, spacing=16)
        self._clamp.set_child(self._root)
        self.set_child(self._clamp)

        self._render_empty()

    def set_host(self, host: dict[str, Any] | None, snapshot: dict[str, Any] | None) -> None:
        self._host = host
        self._snapshot = snapshot
        self._clear_root()
        if host is None:
            self._render_empty()
            return
        self._render_host(host, snapshot)

    def set_services_state(
        self,
        host_id: str,
        report: dict[str, Any] | None = None,
        loading: bool = False,
        error: str | None = None,
    ) -> None:
        if loading:
            self._services_loading.add(host_id)
        else:
            self._services_loading.discard(host_id)
        if report is not None:
            self._services_by_host[host_id] = report
            self._services_errors.pop(host_id, None)
        elif error:
            self._services_errors[host_id] = error
        if self._host and self._host.get("id") == host_id:
            self.set_host(self._host, self._snapshot)

    def _clear_root(self) -> None:
        while True:
            child = self._root.get_first_child()
            if child is None:
                break
            self._root.remove(child)

    def _render_empty(self) -> None:
        status = Adw.StatusPage()
        status.set_icon_name("network-server-symbolic")
        status.set_title("Select a Host")
        status.set_description(
            "Choose a host from the sidebar or press Ctrl+K to jump straight to a server."
        )
        self._root.append(status)

    def _render_host(self, host: dict[str, Any], snap: dict[str, Any] | None) -> None:
        sys_info = (snap or {}).get("system_info") or {}
        profile = host.get("profile") or {}
        reachable = bool((snap or {}).get("reachable"))
        active_ep = (snap or {}).get("active_endpoint") or {}

        # --- Hero Header Card ---
        hero = Gtk.Box(orientation=Gtk.Orientation.VERTICAL, spacing=12)
        hero.add_css_class("portico-metric-card")

        top_row = Gtk.Box(orientation=Gtk.Orientation.HORIZONTAL, spacing=12)
        icon = Gtk.Image.new_from_icon_name(
            os_symbolic_icon(sys_info.get("os_name") or profile.get("os_hint"))
        )
        icon.set_pixel_size(32)
        top_row.append(icon)

        title_col = Gtk.Box(orientation=Gtk.Orientation.VERTICAL, spacing=3)
        title_col.set_hexpand(True)

        name_row = Gtk.Box(orientation=Gtk.Orientation.HORIZONTAL, spacing=8)
        title_lbl = Gtk.Label(label=host.get("name") or "Host")
        title_lbl.add_css_class("title-2")
        title_lbl.set_halign(Gtk.Align.START)
        name_row.append(title_lbl)

        status_pill = Gtk.Label()
        status_pill.add_css_class("portico-pill")
        if snap is None:
            status_pill.set_label("Not Probed")
            status_pill.add_css_class("dim-label")
        elif reachable:
            rtt = active_ep.get("rtt_ms")
            ep_lbl = active_ep.get("label") or "online"
            status_pill.set_label(f"{ep_lbl} · {rtt}ms" if rtt is not None else ep_lbl)
            status_pill.add_css_class(rtt_badge_css_class(rtt))
        else:
            status_pill.set_label("Offline")
            status_pill.add_css_class("portico-pill-danger")
        status_pill.set_valign(Gtk.Align.CENTER)
        name_row.append(status_pill)
        title_col.append(name_row)

        meta_parts = [f"{host.get('username', '')}@{primary_endpoint_label(host)}"]
        if sys_info.get("os_name"):
            meta_parts.append(sys_info["os_name"])
        if sys_info.get("arch"):
            meta_parts.append(sys_info["arch"])
        if sys_info.get("uptime_secs") is not None:
            meta_parts.append(f"up {format_uptime(sys_info['uptime_secs'])}")
        meta_parts.append(auth_display_label(host.get("auth")))

        meta_lbl = Gtk.Label(label=" · ".join(meta_parts))
        meta_lbl.add_css_class("dim-label")
        meta_lbl.add_css_class("portico-mono")
        meta_lbl.set_halign(Gtk.Align.START)
        meta_lbl.set_ellipsize(Pango.EllipsizeMode.END)
        title_col.append(meta_lbl)
        top_row.append(title_col)

        # Primary action buttons
        actions = Gtk.Box(orientation=Gtk.Orientation.HORIZONTAL, spacing=6)
        actions.set_valign(Gtk.Align.CENTER)

        btn_term = Gtk.Button()
        btn_term.set_child(Adw.ButtonContent(icon_name="utilities-terminal-symbolic", label="Terminal"))
        btn_term.add_css_class("suggested-action")
        btn_term.connect("clicked", lambda _b: self._on_open_terminal(host))
        actions.append(btn_term)

        btn_files = Gtk.Button()
        btn_files.set_icon_name("folder-remote-symbolic")
        btn_files.set_tooltip_text("Browse Remote Files")
        btn_files.connect("clicked", lambda _b: self._on_open_files(host))
        actions.append(btn_files)

        btn_refresh = Gtk.Button()
        btn_refresh.set_icon_name("view-refresh-symbolic")
        btn_refresh.set_tooltip_text("Refresh Live Telemetry (Ctrl+R)")
        btn_refresh.connect("clicked", lambda _b: self._on_refresh_host(host))
        actions.append(btn_refresh)

        if self._on_open_auth is not None:
            btn_auth = Gtk.Button()
            btn_auth.set_icon_name("dialog-password-symbolic")
            btn_auth.set_tooltip_text("Smart SSH Auth & Key Enrollment")
            btn_auth.connect("clicked", lambda _b: self._on_open_auth(host))  # type: ignore[misc]
            actions.append(btn_auth)

        btn_edit = Gtk.Button()
        btn_edit.set_icon_name("document-edit-symbolic")
        btn_edit.set_tooltip_text("Edit Host")
        btn_edit.connect("clicked", lambda _b: self._on_edit_host(host))
        actions.append(btn_edit)

        top_row.append(actions)
        hero.append(top_row)

        if snap and snap.get("error"):
            err_lbl = Gtk.Label(label=f"Probe note: {snap['error']}")
            err_lbl.add_css_class("error")
            err_lbl.set_halign(Gtk.Align.START)
            err_lbl.set_wrap(True)
            hero.append(err_lbl)

        self._root.append(hero)

        # --- Telemetry Metric Grid ---
        grid = Gtk.FlowBox()
        grid.set_selection_mode(Gtk.SelectionMode.NONE)
        grid.set_homogeneous(True)
        grid.set_min_children_per_line(2)
        grid.set_max_children_per_line(4)
        grid.set_row_spacing(12)
        grid.set_column_spacing(12)

        cpu = (snap or {}).get("cpu_percent")
        cpu_sub = sys_info.get("cpu_model") or (
            f"{sys_info['cpu_cores']} cores" if sys_info.get("cpu_cores") else "Live CPU delta"
        )
        grid.append(
            self._metric_card(
                "CPU",
                f"{cpu:.1f}%" if cpu is not None else "—",
                cpu_sub,
                (cpu / 100.0) if cpu is not None else None,
            )
        )

        mem = (snap or {}).get("memory") or {}
        mem_used = mem.get("used_bytes")
        mem_total = mem.get("total_bytes")
        mem_frac = (mem_used / mem_total) if (mem_used is not None and mem_total) else None
        grid.append(
            self._metric_card(
                "MEMORY",
                f"{mem_frac * 100:.0f}%" if mem_frac is not None else "—",
                f"{format_bytes(mem_used)} / {format_bytes(mem_total)}" if mem_total else "RAM usage",
                mem_frac,
            )
        )

        disks = (snap or {}).get("disks") or []
        root_disk = next((d for d in disks if d.get("mount") == "/"), disks[0] if disks else None)
        if root_disk:
            d_used = root_disk.get("used_bytes", 0)
            d_total = root_disk.get("total_bytes", 0)
            d_frac = (d_used / d_total) if d_total else None
            grid.append(
                self._metric_card(
                    f"DISK ({root_disk.get('mount', '/')})",
                    f"{d_frac * 100:.0f}%" if d_frac is not None else "—",
                    f"{format_bytes(d_used)} / {format_bytes(d_total)}",
                    d_frac,
                )
            )
        else:
            grid.append(self._metric_card("DISK", "—", "No disk snapshot", None))

        gpus = (snap or {}).get("gpus") or []
        if gpus:
            g0 = gpus[0]
            util = g0.get("utilization_percent")
            temp = g0.get("temperature_c")
            vram_u = g0.get("memory_used_bytes")
            vram_t = g0.get("memory_total_bytes")
            g_sub = g0.get("name") or "GPU"
            if temp is not None:
                g_sub = f"{g_sub} · {temp:.0f}°C"
            if vram_u is not None and vram_t:
                g_sub = f"{g_sub} · {format_bytes(vram_u)}/{format_bytes(vram_t)}"
            grid.append(
                self._metric_card(
                    "GPU",
                    f"{util:.0f}%" if util is not None else "Active",
                    g_sub,
                    (util / 100.0) if util is not None else None,
                )
            )
        else:
            containers = (snap or {}).get("containers") or []
            running = sum(1 for c in containers if (c.get("state") or "").lower() == "running")
            grid.append(
                self._metric_card(
                    "CONTAINERS",
                    str(len(containers)),
                    f"{running} running" if containers else "No Docker containers",
                    None,
                )
            )

        net = (snap or {}).get("network")
        if net:
            rx_bps = net.get("rx_bytes_per_sec")
            tx_bps = net.get("tx_bytes_per_sec")
            rx_tot = net.get("rx_bytes_total") or 0
            tx_tot = net.get("tx_bytes_total") or 0
            if rx_bps is not None and tx_bps is not None:
                net_val = f"↓{format_bytes(rx_bps)}/s ↑{format_bytes(tx_bps)}/s"
            else:
                net_val = "Sampling…"
            grid.append(
                self._metric_card(
                    "NETWORK",
                    net_val,
                    f"Total ↓ {format_bytes(rx_tot)} · ↑ {format_bytes(tx_tot)}",
                    None,
                )
            )

        self._root.append(grid)

        # --- Additional Mounts ---
        if len(disks) > 1:
            disk_group = Adw.PreferencesGroup(title="Storage Volumes")
            for disk in disks:
                used = disk.get("used_bytes", 0)
                total = disk.get("total_bytes", 0)
                pct = (used / total * 100.0) if total else 0.0
                row = Adw.ActionRow(
                    title=disk.get("mount") or "/",
                    subtitle=f"{format_bytes(used)} used of {format_bytes(total)}",
                )
                pill = Gtk.Label(label=f"{pct:.0f}%")
                pill.add_css_class("portico-pill")
                pill.add_css_class(
                    "portico-pill-danger"
                    if pct >= 90
                    else ("portico-pill-warn" if pct >= 75 else "portico-pill-ok")
                )
                pill.set_valign(Gtk.Align.CENTER)
                row.add_suffix(pill)
                disk_group.add(row)
            self._root.append(disk_group)

        # --- Endpoints ---
        ep_group = Adw.PreferencesGroup(title="Network Endpoints")
        probe_btn = Gtk.Button(label="Probe All")
        probe_btn.add_css_class("flat")
        probe_btn.connect("clicked", lambda _b: self._on_probe_endpoints(host))
        ep_group.set_header_suffix(probe_btn)

        for ep in host.get("endpoints") or []:
            is_active = active_ep.get("endpoint_id") == ep.get("id")
            row = Adw.ActionRow(
                title=f"{ep.get('label', 'default')} — {ep.get('address')}:{ep.get('port', 22)}",
                subtitle=f"Priority {ep.get('priority', 0)}"
                + (" · Locked" if ep.get("locked") else ""),
            )
            if is_active and active_ep.get("rtt_ms") is not None:
                badge = Gtk.Label(label=f"Active · {active_ep['rtt_ms']}ms")
                badge.add_css_class("portico-pill")
                badge.add_css_class("portico-pill-ok")
                badge.set_valign(Gtk.Align.CENTER)
                row.add_suffix(badge)
            if self._on_lock_endpoint is not None and len(host.get("endpoints") or []) > 1:
                locked = bool(ep.get("locked"))
                btn_lock = Gtk.Button(label="Unlock" if locked else "Lock")
                btn_lock.add_css_class("flat")
                btn_lock.set_valign(Gtk.Align.CENTER)
                ep_lbl = None if locked else ep.get("label")
                btn_lock.connect("clicked", lambda _b, lbl=ep_lbl: self._on_lock_endpoint(host, lbl))  # type: ignore[misc]
                row.add_suffix(btn_lock)
            ep_group.add(row)
        self._root.append(ep_group)

        # --- Host Services & Auto-Start Inspection ---
        self._render_services_group(host, reachable)

        # --- Host Profile, Cautions & Workspaces ---
        prof_group = Adw.PreferencesGroup(
            title="Host Profile & AI Context",
            description="Shared with both humans and connected AI agents via Portico.",
        )
        if profile.get("purpose"):
            prof_group.add(Adw.ActionRow(title="Purpose", subtitle=profile["purpose"]))
        if profile.get("hardware"):
            prof_group.add(Adw.ActionRow(title="Hardware", subtitle=profile["hardware"]))
        if profile.get("work_dir"):
            prof_group.add(Adw.ActionRow(title="Default Work Dir", subtitle=profile["work_dir"]))
        cautions = profile.get("cautions") or []
        if cautions:
            caution_row = Adw.ActionRow(title="Safety Cautions", subtitle=" • ".join(cautions))
            caution_icon = Gtk.Image.new_from_icon_name("dialog-warning-symbolic")
            caution_row.add_prefix(caution_icon)
            prof_group.add(caution_row)
        workspaces = profile.get("workspaces") or []
        for ws in workspaces:
            ws_sub = ws.get("root") or ws.get("root_path") or ""
            if ws.get("build_cmd"):
                ws_sub += f" · build: {ws['build_cmd']}"
            row = Adw.ActionRow(title=f"Workspace: {ws.get('name', '')}", subtitle=ws_sub)
            row.add_prefix(Gtk.Image.new_from_icon_name("folder-code-symbolic"))
            prof_group.add(row)
        if not any([profile.get("purpose"), profile.get("hardware"), profile.get("work_dir"), cautions, workspaces]):
            prof_group.add(
                Adw.ActionRow(
                    title="No profile metadata set",
                    subtitle="Click Edit Host or run `portico host profile` / `workspace-set`.",
                )
            )
        self._root.append(prof_group)

        # Danger zone
        danger_row = Gtk.Box(orientation=Gtk.Orientation.HORIZONTAL)
        danger_row.set_halign(Gtk.Align.END)
        del_btn = Gtk.Button(label="Remove Host")
        del_btn.add_css_class("destructive-action")
        del_btn.add_css_class("flat")
        del_btn.connect("clicked", lambda _b: self._on_delete_host(host))
        danger_row.append(del_btn)
        self._root.append(danger_row)

    def _metric_card(
        self,
        title: str,
        value: str,
        subtitle: str,
        fraction: float | None,
    ) -> Gtk.Box:
        card = Gtk.Box(orientation=Gtk.Orientation.VERTICAL, spacing=6)
        card.add_css_class("portico-metric-card")

        lbl_t = Gtk.Label(label=title)
        lbl_t.add_css_class("portico-metric-title")
        lbl_t.set_halign(Gtk.Align.START)
        card.append(lbl_t)

        lbl_v = Gtk.Label(label=value)
        lbl_v.add_css_class("portico-metric-value")
        lbl_v.add_css_class("portico-mono")
        lbl_v.set_halign(Gtk.Align.START)
        card.append(lbl_v)

        if fraction is not None:
            clamped = max(0.0, min(1.0, fraction))
            bar = Gtk.ProgressBar()
            bar.set_fraction(clamped)
            bar.add_css_class("portico-bar")
            if clamped >= 0.9:
                bar.add_css_class("portico-bar-danger")
            elif clamped >= 0.75:
                bar.add_css_class("portico-bar-warn")
            card.append(bar)

        lbl_s = Gtk.Label(label=subtitle)
        lbl_s.add_css_class("portico-metric-sub")
        lbl_s.set_halign(Gtk.Align.START)
        lbl_s.set_ellipsize(Pango.EllipsizeMode.END)
        card.append(lbl_s)

        return card

    def _render_services_group(self, host: dict[str, Any], reachable: bool) -> None:
        hid = host.get("id") or ""
        report = self._services_by_host.get(hid)
        is_loading = hid in self._services_loading
        err = self._services_errors.get(hid)

        desc = "Detect running/starting services and boot/login auto-start lists."
        if report:
            s = report.get("summary") or {}
            desc = (
                f"Running {s.get('running', 0)} · Starting {s.get('starting', 0)} · "
                f"Failed {s.get('failed', 0)} · Auto-Start {s.get('auto_start_enabled', 0)}"
            )
            if s.get("auto_start_inactive", 0) > 0:
                desc += f" ({s['auto_start_inactive']} inactive)"

        svc_group = Adw.PreferencesGroup(title="Services & Auto-Start", description=desc)
        hdr_box = Gtk.Box(orientation=Gtk.Orientation.HORIZONTAL, spacing=6)

        for mode_id, lbl in (
            ("active", "Active"),
            ("autostart", "Auto-Start"),
            ("starting", "Starting/Failed"),
            ("all", "All"),
        ):
            btn = Gtk.Button(label=lbl)
            btn.add_css_class("suggested-action" if self._services_mode == mode_id else "flat")
            btn.connect("clicked", lambda _b, m=mode_id: self._switch_services_mode(m))
            hdr_box.append(btn)

        sys_btn = Gtk.Button(label="System: On" if self._services_include_system else "System: Off")
        sys_btn.add_css_class("flat")
        sys_btn.connect("clicked", lambda _b: self._toggle_services_system())
        hdr_box.append(sys_btn)

        if self._on_refresh_services is not None:
            ref_btn = Gtk.Button(label="Checking…" if is_loading else "Check")
            ref_btn.add_css_class("flat")
            ref_btn.set_sensitive(not is_loading and reachable)
            ref_btn.connect("clicked", lambda _b: self._on_refresh_services(host))  # type: ignore[misc]
            hdr_box.append(ref_btn)

        svc_group.set_header_suffix(hdr_box)

        if is_loading and not report:
            svc_group.add(Adw.ActionRow(title="Checking services…", subtitle="Running read-only service & startup probe"))
        elif err and not report:
            svc_group.add(Adw.ActionRow(title="Service check failed", subtitle=err))
        elif not report:
            svc_group.add(
                Adw.ActionRow(
                    title="Not checked yet",
                    subtitle="Click Check to inspect running/starting services and boot auto-start lists.",
                )
            )
        else:
            items = filter_host_services(
                report.get("services") or [],
                mode=self._services_mode,
                include_system=self._services_include_system,
            )
            if not items:
                svc_group.add(
                    Adw.ActionRow(
                        title="No matching services",
                        subtitle="Switch filter tab or toggle System: On to inspect OS services.",
                    )
                )
            else:
                for svc in items[:30]:
                    sub_parts = [svc.get("manager") or "service"]
                    if svc.get("scope") == "user":
                        sub_parts.append("user")
                    if svc.get("pid"):
                        sub_parts.append(f"PID {svc['pid']}")
                    if svc.get("description"):
                        sub_parts.append(str(svc["description"]))
                    row = Adw.ActionRow(title=svc.get("name") or "", subtitle=" · ".join(sub_parts))
                    st_lbl, st_cls = service_state_badge(svc.get("state") or "unknown")
                    pill = Gtk.Label(label=st_lbl)
                    pill.add_css_class("portico-pill")
                    pill.add_css_class(st_cls)
                    pill.set_valign(Gtk.Align.CENTER)
                    row.add_suffix(pill)
                    if svc.get("auto_start"):
                        auto_pill = Gtk.Label(
                            label="Auto-Start (Inactive)"
                            if (svc.get("state") in ("stopped", "failed"))
                            else "Auto-Start"
                        )
                        auto_pill.add_css_class("portico-pill")
                        auto_pill.add_css_class(
                            "portico-pill-warn" if (svc.get("state") in ("stopped", "failed")) else "dim-label"
                        )
                        auto_pill.set_valign(Gtk.Align.CENTER)
                        row.add_suffix(auto_pill)
                    svc_group.add(row)
        self._root.append(svc_group)

    def _switch_services_mode(self, mode: str) -> None:
        self._services_mode = mode
        if self._host is not None:
            self.set_host(self._host, self._snapshot)

    def _toggle_services_system(self) -> None:
        self._services_include_system = not self._services_include_system
        if self._host is not None:
            self.set_host(self._host, self._snapshot)
