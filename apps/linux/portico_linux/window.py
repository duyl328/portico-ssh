"""Main Adw.ApplicationWindow combining NavigationSplitView, ViewStack, and daemon sync."""

from __future__ import annotations

import os
import time
from pathlib import Path
from typing import Any

import gi

gi.require_version("Gtk", "4.0")
gi.require_version("Adw", "1")
from gi.repository import Adw, Gio, GLib, Gtk  # type: ignore[import-untyped]

from portico_linux import APP_ID
from portico_linux.daemon import DaemonClient
from portico_linux.secrets import LinuxKeyStore
from portico_linux.telemetry import TelemetryTracker, install_crash_hook
from portico_linux.views.ai_center_view import AiCenterView
from portico_linux.views.auth_vault_dialogs import (
    present_auth_assistant_dialog,
    present_vault_manager_dialog,
)
from portico_linux.views.containers_view import ContainersView
from portico_linux.views.dialogs import (
    present_host_form_dialog,
    present_preferences_dialog,
    present_quick_switcher,
)
from portico_linux.views.files_view import RemoteFilesView
from portico_linux.views.fleet_view import FleetGridView
from portico_linux.views.host_detail import HostDetailView
from portico_linux.views.sidebar import HostSidebarView
from portico_linux.views.tunnels_view import TunnelsView
from portico_linux.views.terminal_view import TerminalView


class PorticoMainWindow(Adw.ApplicationWindow):
    """Primary native GTK4 + Libadwaita window for Portico SSH Control Plane."""

    def __init__(self, app: Adw.Application, client: DaemonClient) -> None:
        super().__init__(application=app, title="Portico")
        self.set_default_size(1280, 800)
        self.set_size_request(760, 520)

        self._client = client
        self._keystore = LinuxKeyStore(client.data_dir)
        self._telemetry = TelemetryTracker(client)
        install_crash_hook(self._telemetry, Path(client.data_dir) / "logs")
        self._boot_started = time.monotonic()
        self._daemon_status: dict[str, Any] | None = None
        self._hosts: list[dict[str, Any]] = []
        self._snapshots: dict[str, dict[str, Any]] = {}
        self._selected_host_id: str | None = None

        self._toast_overlay = Adw.ToastOverlay()
        self.set_content(self._toast_overlay)

        # Adaptive NavigationSplitView (GNOME HIG)
        self._split = Adw.NavigationSplitView()
        self._split.set_min_sidebar_width(250)
        self._split.set_max_sidebar_width(340)
        self._split.set_sidebar_width_fraction(0.24)
        self._toast_overlay.set_child(self._split)

        self._build_sidebar_pane()
        self._build_content_pane()
        self._register_window_actions()

        # Bootstrap daemon + initial state
        GLib.idle_add(self._bootstrap_daemon)
        GLib.timeout_add_seconds(12, self._periodic_poll)
        GLib.timeout_add_seconds(3, self._poll_local_edits)

    def _build_sidebar_pane(self) -> None:
        sidebar_toolbar = Adw.ToolbarView()

        header = Adw.HeaderBar()
        title_box = Gtk.Box(orientation=Gtk.Orientation.HORIZONTAL, spacing=8)
        title_box.set_valign(Gtk.Align.CENTER)
        title_box.append(self._make_brand_icon(20))
        title_box.append(Adw.WindowTitle(title="Portico", subtitle="SSH Control Plane"))
        header.set_title_widget(title_box)

        btn_add = Gtk.Button(icon_name="list-add-symbolic")
        btn_add.set_tooltip_text("Add Host (Ctrl+N)")
        btn_add.connect("clicked", lambda _b: self.open_add_host())
        header.pack_start(btn_add)

        menu = Gio.Menu()
        menu.append("Fleet Overview Grid", "win.show-fleet")
        menu.append("Quick Jump…", "win.quick-jump")
        menu.append("Import ~/.ssh/config", "win.import-ssh")
        menu.append("Probe All Hosts", "win.probe-all")
        menu.append("Vault & Backup…", "win.unlock-vault")
        menu.append("Preferences", "win.preferences")
        menu.append("About Portico", "win.about")

        menu_btn = Gtk.MenuButton(icon_name="open-menu-symbolic", menu_model=menu)
        menu_btn.set_tooltip_text("Main Menu")
        header.pack_end(menu_btn)

        sidebar_toolbar.add_top_bar(header)

        self._sidebar = HostSidebarView(
            on_select_host=self._select_host,
            on_activate_host=self._activate_host_terminal,
            on_add_host=self.open_add_host,
            on_import_ssh=self.import_ssh_config,
        )
        sidebar_toolbar.set_content(self._sidebar)

        self._split.set_sidebar(Adw.NavigationPage(title="Hosts", child=sidebar_toolbar))

    def _build_content_pane(self) -> None:
        content_toolbar = Adw.ToolbarView()

        self._content_header = Adw.HeaderBar()
        self._view_stack = Adw.ViewStack()

        switcher = Adw.ViewSwitcher()
        switcher.set_stack(self._view_stack)
        switcher.set_policy(Adw.ViewSwitcherPolicy.NARROW)
        self._content_header.set_title_widget(switcher)

        btn_fleet = Gtk.Button(icon_name="view-grid-symbolic")
        btn_fleet.set_tooltip_text("Fleet Overview Grid (Ctrl+0)")
        btn_fleet.connect("clicked", lambda _b: self._view_stack.set_visible_child_name("fleet"))
        self._content_header.pack_start(btn_fleet)

        btn_jump = Gtk.Button(icon_name="system-search-symbolic")
        btn_jump.set_tooltip_text("Quick Jump (Ctrl+K)")
        btn_jump.connect("clicked", lambda _b: self.open_quick_jump())
        self._content_header.pack_start(btn_jump)

        btn_refresh = Gtk.Button(icon_name="view-refresh-symbolic")
        btn_refresh.set_tooltip_text("Refresh Current View (Ctrl+R)")
        btn_refresh.connect("clicked", lambda _b: self.refresh_active())
        self._content_header.pack_end(btn_refresh)

        content_toolbar.add_top_bar(self._content_header)

        # Build primary workspace views
        self._fleet_view = FleetGridView(
            on_select_host=lambda hid: (
                self._select_host(hid),
                self._view_stack.set_visible_child_name("overview"),
            ),
            on_open_terminal=lambda h: self._open_terminal_for_host(h),
            on_probe_all=lambda: self.probe_all_hosts(),
            on_add_host=lambda: self.open_add_host(),
        )
        self._detail_view = HostDetailView(
            on_open_terminal=lambda h: self._open_terminal_for_host(h),
            on_refresh_host=lambda h: self._probe_single_host(h["id"]),
            on_probe_endpoints=lambda h: self._probe_endpoints(h),
            on_edit_host=lambda h: self.open_edit_host(h),
            on_delete_host=lambda h: self._confirm_delete_host(h),
            on_open_files=lambda _h: self._view_stack.set_visible_child_name("files"),
            on_open_auth=lambda h: self.open_auth_assistant(h),
            on_lock_endpoint=lambda h, lbl: self._lock_endpoint(h, lbl),
            on_refresh_services=lambda h: self._probe_host_services(h),
        )
        self._terminal_view = TerminalView(self._client, on_toast=self.show_toast)
        self._containers_view = ContainersView(
            self._client,
            on_refresh_host=lambda: self._probe_selected_host(),
            on_toast=self.show_toast,
        )
        self._files_view = RemoteFilesView(
            self._client,
            on_toast=self.show_toast,
            on_open_terminal_here=lambda d: self._terminal_view.launch_external_terminal(d),
        )
        self._tunnels_view = TunnelsView(self._client, on_toast=self.show_toast)
        self._ai_view = AiCenterView(
            self._client,
            on_toast=self.show_toast,
            on_approvals_changed=self._update_approval_banner,
        )

        self._add_tab("fleet", "Fleet", "view-grid-symbolic", self._fleet_view)
        self._add_tab("overview", "Host", "computer-symbolic", self._detail_view)
        self._add_tab("terminal", "Shell", "utilities-terminal-symbolic", self._terminal_view)
        self._add_tab("docker", "Docker", "application-x-addon-symbolic", self._containers_view)
        self._add_tab("files", "Files", "folder-remote-symbolic", self._files_view)
        self._add_tab("tunnels", "Ports", "network-transmit-receive-symbolic", self._tunnels_view)
        self._ai_page = self._add_tab("ai", "AI", "security-high-symbolic", self._ai_view)
        self._view_stack.set_visible_child_name("overview")

        self._view_stack.connect("notify::visible-child-name", self._on_tab_changed)

        # Wrap stack + approval bar
        content_box = Gtk.Box(orientation=Gtk.Orientation.VERTICAL, spacing=0)
        content_box.append(self._view_stack)

        self._approval_bar = Gtk.Box(orientation=Gtk.Orientation.HORIZONTAL, spacing=10)
        self._approval_bar.add_css_class("portico-approval-banner")
        self._approval_bar.set_visible(False)
        self._approval_lbl = Gtk.Label(label="", hexpand=True, halign=Gtk.Align.START)
        btn_review = Gtk.Button(label="Review")
        btn_review.add_css_class("suggested-action")
        btn_review.connect("clicked", lambda _b: self._view_stack.set_visible_child_name("ai"))
        self._approval_bar.append(Gtk.Image.new_from_icon_name("dialog-warning-symbolic"))
        self._approval_bar.append(self._approval_lbl)
        self._approval_bar.append(btn_review)
        content_box.append(self._approval_bar)

        content_toolbar.set_content(content_box)
        self._split.set_content(Adw.NavigationPage(title="Workspace", child=content_toolbar))

    def _add_tab(self, name: str, title: str, icon: str, child: Gtk.Widget) -> Adw.ViewStackPage:
        page = self._view_stack.add_titled_with_icon(child, name, title, icon)
        return page

    def _register_window_actions(self) -> None:
        actions = [
            ("show-fleet", lambda _a, _p: self._view_stack.set_visible_child_name("fleet")),
            ("quick-jump", lambda _a, _p: self.open_quick_jump()),
            ("import-ssh", lambda _a, _p: self.import_ssh_config()),
            ("probe-all", lambda _a, _p: self.probe_all_hosts()),
            ("unlock-vault", lambda _a, _p: self.open_vault_unlock()),
            ("preferences", lambda _a, _p: self.open_preferences()),
            ("add-host", lambda _a, _p: self.open_add_host()),
            ("refresh", lambda _a, _p: self.refresh_active()),
            ("open-terminal", lambda _a, _p: self._open_selected_terminal()),
            ("about", lambda _a, _p: self.open_about()),
        ]
        for name, cb in actions:
            act = Gio.SimpleAction.new(name, None)
            act.connect("activate", cb)
            self.add_action(act)

    def _make_brand_icon(self, size: int = 20) -> Gtk.Widget:
        local_svg = Path(__file__).resolve().parent.parent / "data" / f"{APP_ID}.svg"
        if local_svg.is_file():
            img = Gtk.Image.new_from_file(str(local_svg))
        else:
            img = Gtk.Image.new_from_icon_name(APP_ID)
        img.set_pixel_size(size)
        img.set_valign(Gtk.Align.CENTER)
        return img

    def open_about(self) -> None:
        if hasattr(Adw, "AboutDialog"):
            dlg = Adw.AboutDialog(
                application_name="Portico",
                application_icon=APP_ID,
                version="0.1.0",
                comments="Native lightweight SSH control plane & AI-safe gateway",
            )
            dlg.present(self)
        else:
            win = Adw.AboutWindow(
                transient_for=self,
                application_name="Portico",
                application_icon=APP_ID,
                version="0.1.0",
                comments="Native lightweight SSH control plane & AI-safe gateway",
            )
            win.present()

    def show_toast(self, message: str) -> None:
        toast = Adw.Toast(title=message, timeout=3)
        self._toast_overlay.add_toast(toast)
        lower = message.lower()
        if "failed" in lower or "error" in lower:
            self._telemetry.track_error("toast.error", message)

    def _bootstrap_daemon(self) -> bool:
        try:
            self._daemon_status = self._client.ensure_running()
        except Exception as exc:  # noqa: BLE001
            self.show_toast(f"Daemon error: {exc}")
            return False

        boot_ms = int((time.monotonic() - self._boot_started) * 1000)
        self._telemetry.track("cold_start", name="linux.bootstrap", duration_ms=boot_ms)
        self._sync_vault_status()
        self.load_hosts_and_snapshots()
        self._ai_view.refresh()
        return False

    def _sync_vault_status(self) -> None:
        st = self._daemon_status or {}
        inited = bool(st.get("vault_initialized"))
        unlocked = bool(st.get("vault_unlocked"))
        self._sidebar.set_vault_status(inited, unlocked)

        # Auto-unlock via Linux Secret Service / local device key if initialized & locked
        if inited and not unlocked:
            key = self._keystore.load_key()
            if key:
                self._client.call_async(
                    "vault.unlock",
                    {"passphrase": key},
                    on_success=lambda _r: self._sidebar.set_vault_status(True, True),
                    on_error=lambda _e: None,
                )

    def load_hosts_and_snapshots(self) -> None:
        self._client.call_async(
            "host.list",
            {},
            on_success=self._on_hosts_loaded,
            on_error=lambda err: self.show_toast(f"Failed to load hosts: {err}"),
        )
        self._client.call_async(
            "host.snapshots",
            {},
            on_success=self._on_snapshots_loaded,
            on_error=lambda _e: None,
        )

    def _on_hosts_loaded(self, hosts: list[dict[str, Any]]) -> None:
        self._hosts = hosts or []
        if self._hosts and (
            self._selected_host_id is None
            or not any(h["id"] == self._selected_host_id for h in self._hosts)
        ):
            self._selected_host_id = self._hosts[0]["id"]
        elif not self._hosts:
            self._selected_host_id = None
        self._sync_views()
        if self._selected_host_id and self._selected_host_id not in self._snapshots:
            self._probe_single_host(self._selected_host_id)

    def _on_snapshots_loaded(self, snaps: list[dict[str, Any]]) -> None:
        for s in snaps or []:
            hid = s.get("host_id")
            if hid:
                self._snapshots[hid] = s
        self._sync_views()

    def _selected_host(self) -> dict[str, Any] | None:
        if not self._selected_host_id:
            return None
        return next((h for h in self._hosts if h["id"] == self._selected_host_id), None)

    def _sync_views(self) -> None:
        host = self._selected_host()
        snap = self._snapshots.get(host["id"]) if host else None
        self._sidebar.update_data(self._hosts, self._snapshots, self._selected_host_id)
        self._fleet_view.update_data(self._hosts, self._snapshots)
        self._detail_view.set_host(host, snap)
        self._terminal_view.set_host(host)
        self._containers_view.set_data(host, snap)
        self._ai_view.set_host(host)
        if self._view_stack.get_visible_child_name() == "files":
            self._files_view.set_host(host)
        elif self._view_stack.get_visible_child_name() == "tunnels":
            self._tunnels_view.set_host(host)

    def _select_host(self, host_id: str) -> None:
        self._selected_host_id = host_id
        self._sync_views()
        host = self._selected_host()
        if host:
            self._telemetry.track("ui_nav", name="nav.select_host", detail=host.get("name"))
        if host_id not in self._snapshots:
            self._probe_single_host(host_id)

    def _activate_host_terminal(self, host_id: str) -> None:
        self._selected_host_id = host_id
        self._sync_views()
        host = self._selected_host()
        if host:
            self._open_terminal_for_host(host)

    def _open_selected_terminal(self) -> None:
        host = self._selected_host()
        if host:
            self._open_terminal_for_host(host)

    def _open_terminal_for_host(self, host: dict[str, Any]) -> None:
        self._telemetry.track("ui_action", name="terminal.open", detail=host.get("name"))
        self._terminal_view.set_host(host)
        self._view_stack.set_visible_child_name("terminal")
        self._terminal_view.connect_current_host()

    def _on_tab_changed(self, stack: Adw.ViewStack, _pspec: Any) -> None:
        name = stack.get_visible_child_name()
        if name:
            self._telemetry.track("ui_nav", name="nav.tab", detail=name)
        host = self._selected_host()
        if name == "files":
            self._files_view.set_host(host)
        elif name == "tunnels":
            self._tunnels_view.set_host(host)
        elif name == "ai":
            self._ai_view.refresh()
        self._refresh_approval_bar_visibility()

    def _probe_selected_host(self) -> None:
        if self._selected_host_id:
            self._probe_single_host(self._selected_host_id)

    def _probe_single_host(self, host_id: str) -> None:
        self._client.call_async(
            "host.snapshot",
            {"host": host_id, "include_docker_stats": True, "refresh_static_hw": True},
            on_success=lambda snap: self._on_snapshots_loaded([snap]),
            on_error=lambda err: self.show_toast(f"Probe failed: {err}"),
            timeout=25.0,
        )

    def _probe_endpoints(self, host: dict[str, Any]) -> None:
        self.show_toast(f"Probing endpoints for {host['name']}…")
        self._client.call_async(
            "host.probe_endpoints",
            {"host": host["id"]},
            on_success=lambda sel: self._on_probe_endpoints_done(host["name"], sel),
            on_error=lambda err: self.show_toast(f"Endpoint probe failed: {err}"),
        )

    def _on_probe_endpoints_done(self, host_name: str, sel: dict[str, Any]) -> None:
        chosen = sel.get("selected")
        if chosen:
            self.show_toast(
                f"{host_name}: {chosen.get('label')} ({chosen.get('address')}) · {chosen.get('rtt_ms', '?')}ms"
            )
        else:
            self.show_toast(f"{host_name}: no reachable endpoints")

    def _probe_host_services(self, host: dict[str, Any]) -> None:
        hid = host["id"]
        self._detail_view.set_services_state(hid, loading=True)
        self._client.call_async(
            "host.services",
            {"host": hid, "mode": "all", "include_system": True},
            on_success=lambda report: self._detail_view.set_services_state(
                hid, report=report, loading=False
            ),
            on_error=lambda err: (
                self._detail_view.set_services_state(hid, loading=False, error=str(err)),
                self.show_toast(f"Service check failed: {err}"),
            ),
            timeout=25.0,
        )

    def probe_all_hosts(self) -> None:
        self.show_toast("Probing all hosts…")
        self._client.call_async(
            "host.probe_all",
            {},
            on_success=lambda snaps: (
                self._on_snapshots_loaded(snaps),
                self.show_toast(f"Updated {len(snaps or [])} host snapshots"),
            ),
            on_error=lambda err: self.show_toast(f"Probe all failed: {err}"),
            timeout=30.0,
        )

    def refresh_active(self) -> None:
        tab = self._view_stack.get_visible_child_name()
        if tab == "files":
            self._files_view.refresh()
        elif tab == "tunnels":
            self._tunnels_view.refresh()
        elif tab == "ai":
            self._ai_view.refresh()
        else:
            self._probe_selected_host()

    def _periodic_poll(self) -> bool:
        self._client.call_async(
            "approval.list",
            {"only_pending": True},
            on_success=lambda items: self._update_approval_banner(len(items or [])),
            on_error=lambda _e: None,
        )
        return True

    def _update_approval_banner(self, pending_count: int) -> None:
        self._pending_approvals_count = pending_count
        self._ai_page.set_badge_number(pending_count)
        self._ai_page.set_needs_attention(pending_count > 0)
        if pending_count > 0:
            self._approval_lbl.set_label(
                f"{pending_count} pending AI command approval(s) waiting for review"
            )
        self._refresh_approval_bar_visibility()

    def _refresh_approval_bar_visibility(self) -> None:
        count = getattr(self, "_pending_approvals_count", 0)
        on_ai_tab = self._view_stack.get_visible_child_name() == "ai"
        self._approval_bar.set_visible(count > 0 and not on_ai_tab)

    def open_add_host(self) -> None:
        present_host_form_dialog(
            self,
            self._client,
            on_saved=lambda h: (
                self.show_toast(f"Added host '{h.get('name')}'"),
                setattr(self, "_selected_host_id", h.get("id")),
                self.load_hosts_and_snapshots(),
            ),
            on_toast=self.show_toast,
        )

    def open_edit_host(self, host: dict[str, Any]) -> None:
        present_host_form_dialog(
            self,
            self._client,
            on_saved=lambda h: (
                self.show_toast(f"Updated host '{h.get('name')}'"),
                self.load_hosts_and_snapshots(),
            ),
            on_toast=self.show_toast,
            existing=host,
        )

    def _confirm_delete_host(self, host: dict[str, Any]) -> None:
        dlg = Adw.AlertDialog(
            heading=f"Remove '{host.get('name')}'?",
            body="This removes the host entry from Portico (remote server is untouched).",
        )
        dlg.add_response("cancel", "Cancel")
        dlg.add_response("remove", "Remove")
        dlg.set_response_appearance("remove", Adw.ResponseAppearance.DESTRUCTIVE)

        def _resp(_d: Adw.AlertDialog, choice: str) -> None:
            if choice != "remove":
                return
            self._client.call_async(
                "host.remove",
                {"query": host["id"]},
                on_success=lambda _r: (
                    self.show_toast(f"Removed '{host.get('name')}'"),
                    self.load_hosts_and_snapshots(),
                ),
                on_error=lambda err: self.show_toast(f"Remove failed: {err}"),
            )

        dlg.connect("response", _resp)
        dlg.present(self)

    def import_ssh_config(self) -> None:
        ssh_cfg = os.path.expanduser("~/.ssh/config")
        self._client.call_async(
            "host.import_ssh_config",
            {"path": ssh_cfg},
            on_success=lambda res: (
                self.show_toast(
                    f"Imported {res.get('imported', 0)} host(s) from ~/.ssh/config "
                    f"({res.get('skipped', 0)} existing skipped)"
                ),
                self.load_hosts_and_snapshots(),
            ),
            on_error=lambda err: self.show_toast(f"SSH config import failed: {err}"),
        )

    def open_quick_jump(self) -> None:
        def _jump(host_id: str, launch_term: bool) -> None:
            self._select_host(host_id)
            if launch_term:
                host = self._selected_host()
                if host:
                    self._open_terminal_for_host(host)

        present_quick_switcher(self, self._hosts, on_select=_jump)

    def _poll_local_edits(self) -> bool:
        self._files_view.poll_local_edits()
        return True

    def _lock_endpoint(self, host: dict[str, Any], endpoint_label: str | None) -> None:
        self._client.call_async(
            "host.lock_endpoint",
            {"host": host["id"], "endpoint_label": endpoint_label},
            on_success=lambda _r: (
                self.show_toast(
                    f"Locked endpoint '{endpoint_label}'" if endpoint_label else "Unlocked endpoint selection"
                ),
                self.load_hosts_and_snapshots(),
            ),
            on_error=lambda err: self.show_toast(f"Endpoint lock failed: {err}"),
        )

    def open_auth_assistant(self, host: dict[str, Any]) -> None:
        present_auth_assistant_dialog(
            self,
            self._client,
            host,
            on_updated=self.load_hosts_and_snapshots,
            on_toast=self.show_toast,
        )

    def open_vault_unlock(self) -> None:
        present_vault_manager_dialog(
            self,
            self._client,
            self._keystore,
            on_status_changed=self._refresh_daemon_status,
            on_toast=self.show_toast,
        )

    def _refresh_daemon_status(self) -> None:
        self._client.call_async(
            "daemon.status",
            {},
            on_success=lambda st: (
                setattr(self, "_daemon_status", st),
                self._sidebar.set_vault_status(
                    bool(st.get("vault_initialized")),
                    bool(st.get("vault_unlocked")),
                ),
            ),
            on_error=lambda _e: None,
        )

    def open_preferences(self) -> None:
        present_preferences_dialog(
            self,
            self._client,
            self._keystore,
            self._daemon_status,
            on_toast=self.show_toast,
        )
