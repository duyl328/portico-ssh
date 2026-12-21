"""Native Libadwaita dialogs: Add/Edit Host, Quick Switcher (Ctrl+K), Vault Unlock, Preferences."""

from __future__ import annotations

import os
import uuid
from typing import Any, Callable

import gi

gi.require_version("Gtk", "4.0")
gi.require_version("Adw", "1")
from gi.repository import Adw, Gtk  # type: ignore[import-untyped]

from portico_linux.daemon import DaemonClient
from portico_linux.models import host_matches_query, primary_endpoint_label
from portico_linux.secrets import LinuxKeyStore
from portico_linux.telemetry import export_diagnostic_bundle


def present_host_form_dialog(
    parent: Gtk.Widget,
    client: DaemonClient,
    on_saved: Callable[[dict[str, Any]], None],
    on_toast: Callable[[str], None],
    existing: dict[str, Any] | None = None,
) -> None:
    """Present an Adw.Dialog to create or edit a managed host."""
    is_edit = existing is not None
    dlg = Adw.Dialog(title="Edit Host" if is_edit else "Add Host")
    dlg.set_content_width(480)
    dlg.set_content_height(520)

    toolbar = Adw.ToolbarView()
    header = Adw.HeaderBar()
    btn_save = Gtk.Button(label="Save")
    btn_save.add_css_class("suggested-action")
    header.pack_end(btn_save)
    toolbar.add_top_bar(header)

    page = Adw.PreferencesPage()

    # Basic connection group
    basic = Adw.PreferencesGroup(title="Connection")
    name_row = Adw.EntryRow(title="Display Name")
    user_row = Adw.EntryRow(title="Username")
    host_row = Adw.EntryRow(title="Address / IP")
    port_row = Adw.EntryRow(title="SSH Port")
    group_row = Adw.EntryRow(title="Group (optional)")
    key_row = Adw.EntryRow(title="Private Key Path (optional)")

    if existing:
        ep = (existing.get("endpoints") or [{}])[0]
        name_row.set_text(existing.get("name") or "")
        user_row.set_text(existing.get("username") or "")
        host_row.set_text(ep.get("address") or "")
        port_row.set_text(str(ep.get("port", 22)))
        group_row.set_text(existing.get("group") or "")
        auth = existing.get("auth") or {}
        if auth.get("type") == "external_key_file":
            key_row.set_text(auth.get("path") or "")
    else:
        user_row.set_text(os.environ.get("USER", "root"))
        port_row.set_text("22")

    for r in (name_row, user_row, host_row, port_row, group_row, key_row):
        basic.add(r)
    page.add(basic)

    # Profile group
    prof = Adw.PreferencesGroup(title="Device Profile & AI Context")
    purpose_row = Adw.EntryRow(title="Purpose")
    hw_row = Adw.EntryRow(title="Hardware")
    workdir_row = Adw.EntryRow(title="Default Work Dir")
    cautions_row = Adw.EntryRow(title="Cautions (comma-separated)")

    if existing:
        p = existing.get("profile") or {}
        purpose_row.set_text(p.get("purpose") or "")
        hw_row.set_text(p.get("hardware") or "")
        workdir_row.set_text(p.get("work_dir") or "")
        cautions_row.set_text(", ".join(p.get("cautions") or []))

    for r in (purpose_row, hw_row, workdir_row, cautions_row):
        prof.add(r)
    page.add(prof)

    toolbar.set_content(page)
    dlg.set_child(toolbar)

    def _submit(_btn: Gtk.Button) -> None:
        name = name_row.get_text().strip()
        user = user_row.get_text().strip()
        addr = host_row.get_text().strip()
        port_str = port_row.get_text().strip() or "22"
        if not name or not user or not addr or not port_str.isdigit():
            on_toast("Name, username, address, and valid numeric port are required.")
            return
        port = int(port_str)
        grp = group_row.get_text().strip() or None
        key_path = key_row.get_text().strip()
        auth: dict[str, Any] = (
            {"type": "external_key_file", "path": os.path.expanduser(key_path)}
            if key_path
            else {"type": "agent_or_default"}
        )
        cautions = [c.strip() for c in cautions_row.get_text().split(",") if c.strip()]
        profile = {
            "purpose": purpose_row.get_text().strip() or None,
            "hardware": hw_row.get_text().strip() or None,
            "work_dir": workdir_row.get_text().strip() or None,
            "key_services": (existing.get("profile") or {}).get("key_services", []) if existing else [],
            "cautions": cautions,
        }

        if is_edit and existing is not None:
            endpoints = list(existing.get("endpoints") or [])
            if endpoints:
                endpoints[0] = {**endpoints[0], "address": addr, "port": port}
            else:
                endpoints = [
                    {
                        "id": str(uuid.uuid4()),
                        "label": "default",
                        "address": addr,
                        "port": port,
                        "priority": 0,
                        "locked": False,
                    }
                ]
            payload = {
                "query": existing["id"],
                "name": name,
                "group": grp,
                "username": user,
                "endpoints": endpoints,
                "auth": auth,
                "profile": profile,
            }
            method = "host.update"
        else:
            payload = {
                "name": name,
                "group": grp,
                "username": user,
                "endpoints": [
                    {
                        "id": str(uuid.uuid4()),
                        "label": "default",
                        "address": addr,
                        "port": port,
                        "priority": 0,
                        "locked": False,
                    }
                ],
                "auth": auth,
                "profile": profile,
            }
            method = "host.add"

        btn_save.set_sensitive(False)
        client.call_async(
            method,
            payload,
            on_success=lambda host: (dlg.close(), on_saved(host)),
            on_error=lambda err: (btn_save.set_sensitive(True), on_toast(f"Save failed: {err}")),
        )

    btn_save.connect("clicked", _submit)
    dlg.present(parent)


def present_quick_switcher(
    parent: Gtk.Widget,
    hosts: list[dict[str, Any]],
    on_select: Callable[[str, bool], None],
) -> None:
    """Keyboard-first fuzzy host launcher (Ctrl+K). Enter opens host; Shift+Enter launches terminal."""
    dlg = Adw.Dialog(title="Quick Jump")
    dlg.set_content_width(460)
    dlg.set_content_height(380)

    box = Gtk.Box(orientation=Gtk.Orientation.VERTICAL, spacing=0)
    entry = Gtk.SearchEntry(placeholder_text="Type host name, IP, tag, or role…")
    entry.set_margin_top(12)
    entry.set_margin_bottom(10)
    entry.set_margin_start(12)
    entry.set_margin_end(12)
    box.append(entry)
    box.append(Gtk.Separator(orientation=Gtk.Orientation.HORIZONTAL))

    scrolled = Gtk.ScrolledWindow(vexpand=True)
    listbox = Gtk.ListBox(selection_mode=Gtk.SelectionMode.SINGLE)
    scrolled.set_child(listbox)
    box.append(scrolled)
    dlg.set_child(box)

    def _populate() -> None:
        while True:
            row = listbox.get_first_child()
            if row is None:
                break
            listbox.remove(row)
        q = entry.get_text()
        matches = [h for h in hosts if host_matches_query(h, q)]
        for h in matches[:25]:
            row = Gtk.ListBoxRow()
            row._host_id = h["id"]  # type: ignore[attr-defined]
            rbox = Gtk.Box(orientation=Gtk.Orientation.HORIZONTAL, spacing=8)
            rbox.set_margin_top(8)
            rbox.set_margin_bottom(8)
            rbox.set_margin_start(12)
            rbox.set_margin_end(12)
            lbl = Gtk.Label(label=h.get("name", ""), hexpand=True, halign=Gtk.Align.START)
            lbl.add_css_class("heading")
            sub = Gtk.Label(
                label=f"{h.get('username', '')}@{primary_endpoint_label(h)}",
                halign=Gtk.Align.END,
            )
            sub.add_css_class("dim-label")
            sub.add_css_class("portico-mono")
            rbox.append(lbl)
            rbox.append(sub)
            row.set_child(rbox)
            listbox.append(row)
        first = listbox.get_first_child()
        if isinstance(first, Gtk.ListBoxRow):
            listbox.select_row(first)

    def _activate(row: Gtk.ListBoxRow | None, open_terminal: bool = False) -> None:
        if row is None:
            row = listbox.get_selected_row()
        host_id = getattr(row, "_host_id", None)
        if host_id:
            dlg.close()
            on_select(host_id, open_terminal)

    entry.connect("search-changed", lambda _e: _populate())
    entry.connect("activate", lambda _e: _activate(None, open_terminal=True))
    listbox.connect("row-activated", lambda _lb, r: _activate(r, open_terminal=False))

    _populate()
    dlg.present(parent)
    entry.grab_focus()


def present_vault_unlock_dialog(
    parent: Gtk.Widget,
    client: DaemonClient,
    on_unlocked: Callable[[], None],
    on_toast: Callable[[str], None],
) -> None:
    dlg = Adw.AlertDialog(
        heading="Unlock Portico Vault",
        body="Enter your vault master passphrase to unlock stored SSH credentials in porticod memory.",
    )
    entry = Gtk.PasswordEntry()
    entry.set_show_peek_icon(True)
    dlg.set_extra_child(entry)
    dlg.add_response("cancel", "Cancel")
    dlg.add_response("unlock", "Unlock")
    dlg.set_response_appearance("unlock", Adw.ResponseAppearance.SUGGESTED)
    dlg.set_default_response("unlock")

    def _on_resp(_d: Adw.AlertDialog, resp: str) -> None:
        if resp != "unlock":
            return
        pw = entry.get_text()
        if not pw:
            return
        client.call_async(
            "vault.unlock",
            {"passphrase": pw},
            on_success=lambda _r: (on_toast("Vault unlocked"), on_unlocked()),
            on_error=lambda err: on_toast(f"Vault unlock failed: {err}"),
        )

    dlg.connect("response", _on_resp)
    dlg.present(parent)


def present_preferences_dialog(
    parent: Gtk.Widget,
    client: DaemonClient,
    keystore: LinuxKeyStore,
    daemon_status: dict[str, Any] | None,
    on_toast: Callable[[str], None],
) -> None:
    """Native Adw.PreferencesDialog for appearance, Linux Secret Service, daemon, and AI agents."""
    dlg = Adw.PreferencesDialog(title="Preferences")

    # Appearance page
    page_ui = Adw.PreferencesPage(title="General", icon_name="preferences-system-symbolic")
    grp_theme = Adw.PreferencesGroup(title="Appearance")
    scheme_combo = Adw.ComboRow(
        title="Color Scheme",
        subtitle="Follow GNOME desktop dark/light preference or force a scheme",
    )
    scheme_combo.set_model(Gtk.StringList.new(["Follow System", "Light", "Dark"]))
    style_mgr = Adw.StyleManager.get_default()
    cur_scheme = style_mgr.get_color_scheme()
    if cur_scheme == Adw.ColorScheme.FORCE_LIGHT:
        scheme_combo.set_selected(1)
    elif cur_scheme == Adw.ColorScheme.FORCE_DARK:
        scheme_combo.set_selected(2)
    else:
        scheme_combo.set_selected(0)

    def _on_scheme(row: Adw.ComboRow, _p: Any) -> None:
        idx = row.get_selected()
        mapping = [
            Adw.ColorScheme.DEFAULT,
            Adw.ColorScheme.FORCE_LIGHT,
            Adw.ColorScheme.FORCE_DARK,
        ]
        style_mgr.set_color_scheme(mapping[idx])

    scheme_combo.connect("notify::selected", _on_scheme)
    grp_theme.add(scheme_combo)
    page_ui.add(grp_theme)

    # Linux Keyring & Daemon info
    ks = keystore.status()
    grp_sys = Adw.PreferencesGroup(title="Linux Control Plane & Keyring")
    grp_sys.add(Adw.ActionRow(title="Vault Device Key Storage", subtitle=ks.label))
    grp_sys.add(Adw.ActionRow(title="IPC Unix Socket", subtitle=client.socket_path))
    if daemon_status:
        grp_sys.add(
            Adw.ActionRow(
                title=f"porticod v{daemon_status.get('version', '?')} (PID {daemon_status.get('pid', '?')})",
                subtitle=f"Data dir: {daemon_status.get('data_dir', '')}",
            )
        )
    page_ui.add(grp_sys)

    # AI Agent integration
    grp_ai = Adw.PreferencesGroup(
        title="AI Agent Discovery",
        description="Install Portico SKILL.md & MCP config into detected local coding agents.",
    )
    row_install = Adw.ActionRow(
        title="Install Portico Skill & MCP",
        subtitle="Incrementally registers Portico for Antigravity, Claude Code, Codex, and Cursor",
    )
    btn_install = Gtk.Button(label="Install")
    btn_install.set_valign(Gtk.Align.CENTER)
    btn_install.connect(
        "clicked",
        lambda _b: client.call_async(
            "agent.install",
            {},
            on_success=lambda _r: on_toast("Installed Portico Skill & MCP for detected agents"),
            on_error=lambda err: on_toast(f"Agent install failed: {err}"),
        ),
    )
    row_install.add_suffix(btn_install)
    grp_ai.add(row_install)
    page_ui.add(grp_ai)

    # Internal Verbose Logging & 1-Click Diagnostic Export (team dogfooding)
    grp_diag = Adw.PreferencesGroup(
        title="Internal Diagnostics & Feedback",
        description="Sanitized local telemetry only (never includes private keys, passwords, or tokens).",
    )
    sw_verbose = Adw.SwitchRow(
        title="Internal Verbose Logging",
        subtitle="Record UI navigation, approvals, and non-polling RPC latency into daily logs",
    )
    sw_verbose.set_active(True)
    updating_verbose = {"busy": False}

    def _load_verbose_cfg(cfg: dict[str, Any]) -> None:
        updating_verbose["busy"] = True
        sw_verbose.set_active(bool((cfg or {}).get("verbose_logging", True)))
        updating_verbose["busy"] = False

    client.call_async(
        "telemetry.config.get",
        {},
        on_success=_load_verbose_cfg,
        on_error=lambda _e: None,
    )

    def _on_verbose_toggled(row: Adw.SwitchRow, _p: Any) -> None:
        if updating_verbose["busy"]:
            return
        val = row.get_active()
        client.call_async(
            "telemetry.config.set",
            {"verbose_logging": val},
            on_success=lambda _r: on_toast(
                "Internal verbose logging enabled" if val else "Internal verbose logging disabled"
            ),
            on_error=lambda err: on_toast(f"Failed to save logging setting: {err}"),
        )

    sw_verbose.connect("notify::active", _on_verbose_toggled)
    grp_diag.add(sw_verbose)

    note_row = Adw.EntryRow(title="Feedback Note (optional)")
    grp_diag.add(note_row)

    row_export = Adw.ActionRow(
        title="Export Diagnostic & Error Bundle",
        subtitle="Creates a sanitized JSON report with recent errors, stats, and structured logs",
    )
    btn_export = Gtk.Button(label="Export")
    btn_export.add_css_class("suggested-action")
    btn_export.set_valign(Gtk.Align.CENTER)
    btn_export.connect(
        "clicked",
        lambda _b: export_diagnostic_bundle(
            client,
            user_note=note_row.get_text(),
            on_success=lambda res: on_toast(
                f"Exported diagnostic bundle ({res.get('recent_errors_included', 0)} errors) -> {res.get('output_path', '')}"
            ),
            on_error=lambda err: on_toast(f"Diagnostic export failed: {err}"),
        ),
    )
    row_export.add_suffix(btn_export)
    grp_diag.add(row_export)
    page_ui.add(grp_diag)

    dlg.add(page_ui)
    dlg.present(parent)
