"""Smart SSH Auth Cascade, Password-to-Key Enrollment, and Vault Manager dialogs."""

from __future__ import annotations

from pathlib import Path
from typing import Any, Callable

import gi

gi.require_version("Gtk", "4.0")
gi.require_version("Adw", "1")
from gi.repository import Adw, Gtk  # type: ignore[import-untyped]

from portico_linux.daemon import DaemonClient
from portico_linux.secrets import LinuxKeyStore


def present_auth_assistant_dialog(
    parent: Gtk.Widget,
    client: DaemonClient,
    host: dict[str, Any],
    on_updated: Callable[[], None],
    on_toast: Callable[[str], None],
) -> None:
    """Present 4-tier smart auth test, password-to-Ed25519 enrollment, and dedicated key upgrade."""
    dlg = Adw.Dialog(title=f"SSH Auth — {host.get('name', 'Host')}")
    dlg.set_content_width(500)
    dlg.set_content_height(480)

    toolbar = Adw.ToolbarView()
    toolbar.add_top_bar(Adw.HeaderBar())

    page = Adw.PreferencesPage()

    # 1. Auto cascade probe
    grp_auto = Adw.PreferencesGroup(
        title="Smart Auth Cascade",
        description="Automatically tries Vault keys, local ~/.ssh keys, and system SSH agent.",
    )
    status_row = Adw.ActionRow(
        title="Current Binding",
        subtitle=f"Type: {(host.get('auth') or {}).get('type', 'agent_or_default')}",
    )
    btn_auto = Gtk.Button(label="Run Auto Auth")
    btn_auto.add_css_class("suggested-action")
    btn_auto.set_valign(Gtk.Align.CENTER)

    def _run_auto(_b: Gtk.Button) -> None:
        btn_auto.set_sensitive(False)
        status_row.set_subtitle("Testing candidate keys…")

        def _ok(res: dict[str, Any]) -> None:
            btn_auto.set_sensitive(True)
            if res.get("authenticated"):
                msg = f"Authenticated via {res.get('matched_label') or res.get('matched_source')}"
                status_row.set_subtitle(msg)
                on_toast(msg)
                on_updated()
            else:
                g = res.get("guidance") or {}
                status_row.set_subtitle(g.get("summary") or res.get("error") or "No key matched")

        client.call_async(
            "host.auto_auth",
            {"host": host["id"]},
            on_success=_ok,
            on_error=lambda err: (btn_auto.set_sensitive(True), status_row.set_subtitle(str(err))),
            timeout=25.0,
        )

    btn_auto.connect("clicked", _run_auto)
    status_row.add_suffix(btn_auto)
    grp_auto.add(status_row)

    # Upgrade to dedicated per-host Ed25519 key
    upgrade_row = Adw.ActionRow(
        title="Upgrade to Dedicated Ed25519 Key",
        subtitle="Generates an isolated vault key, deploys it, and verifies passwordless login.",
    )
    btn_upg = Gtk.Button(label="Upgrade Key")
    btn_upg.set_valign(Gtk.Align.CENTER)
    btn_upg.connect(
        "clicked",
        lambda _b: client.call_async(
            "host.upgrade_to_dedicated_key",
            {"host": host["id"]},
            on_success=lambda res: (
                on_toast(f"Upgraded {host.get('name')} to dedicated key"),
                on_updated(),
                dlg.close(),
            ),
            on_error=lambda err: on_toast(f"Key upgrade failed: {err}"),
            timeout=30.0,
        ),
    )
    upgrade_row.add_suffix(btn_upg)
    grp_auto.add(upgrade_row)
    page.add(grp_auto)

    # 2. First-time password login + enroll
    grp_pw = Adw.PreferencesGroup(
        title="First-Time Password Login",
        description="Connect once with password and automatically deploy a dedicated Ed25519 key.",
    )
    pw_row = Adw.PasswordEntryRow(title="SSH Password")
    grp_pw.add(pw_row)

    mode_row = Adw.ComboRow(title="Credential Mode")
    mode_row.set_model(Gtk.StringList.new(["Enroll Dedicated Key (Recommended)", "Save Password in Vault"]))
    grp_pw.add(mode_row)

    act_box = Gtk.Box(orientation=Gtk.Orientation.HORIZONTAL, halign=Gtk.Align.END)
    act_box.set_margin_top(8)
    btn_pw = Gtk.Button(label="Connect & Enroll")
    btn_pw.add_css_class("suggested-action")

    def _connect_pw(_b: Gtk.Button) -> None:
        pw = pw_row.get_text()
        if not pw:
            on_toast("Enter SSH password first")
            return
        save_mode = "enroll_dedicated_key" if mode_row.get_selected() == 0 else "save_password"
        btn_pw.set_sensitive(False)
        client.call_async(
            "host.connect_with_password",
            {"host": host["id"], "password": pw, "save_mode": save_mode},
            on_success=lambda _r: (
                on_toast(f"Authenticated {host.get('name')} ({save_mode})"),
                on_updated(),
                dlg.close(),
            ),
            on_error=lambda err: (btn_pw.set_sensitive(True), on_toast(f"Auth failed: {err}")),
            timeout=30.0,
        )

    btn_pw.connect("clicked", _connect_pw)
    act_box.append(btn_pw)
    grp_pw.add(act_box)
    page.add(grp_pw)

    toolbar.set_content(page)
    dlg.set_child(toolbar)
    dlg.present(parent)


def present_vault_manager_dialog(
    parent: Gtk.Widget,
    client: DaemonClient,
    keystore: LinuxKeyStore,
    on_status_changed: Callable[[], None],
    on_toast: Callable[[str], None],
) -> None:
    """Full Vault Manager: init/unlock/lock, list/delete secrets, encrypted backup export/import."""
    dlg = Adw.Dialog(title="Portico Vault")
    dlg.set_content_width(540)
    dlg.set_content_height(560)

    toolbar = Adw.ToolbarView()
    toolbar.add_top_bar(Adw.HeaderBar())
    page = Adw.PreferencesPage()
    toolbar.set_content(page)
    dlg.set_child(toolbar)

    grp_state = Adw.PreferencesGroup(title="Vault Status & Keyring")
    state_row = Adw.ActionRow(title="Loading vault status…", subtitle=keystore.status().label)
    grp_state.add(state_row)

    pass_row = Adw.PasswordEntryRow(title="Master Passphrase (blank = use Linux Keyring device key)")
    grp_state.add(pass_row)

    btn_bar = Gtk.Box(orientation=Gtk.Orientation.HORIZONTAL, spacing=8, halign=Gtk.Align.END)
    btn_bar.set_margin_top(8)
    btn_init_unlock = Gtk.Button(label="Init / Unlock")
    btn_init_unlock.add_css_class("suggested-action")
    btn_lock = Gtk.Button(label="Lock Vault")
    btn_bar.append(btn_lock)
    btn_bar.append(btn_init_unlock)
    grp_state.add(btn_bar)
    page.add(grp_state)

    grp_secrets = Adw.PreferencesGroup(
        title="Stored Credentials",
        description="Private keys and passwords remain encrypted at rest (Argon2id + XChaCha20-Poly1305).",
    )
    page.add(grp_secrets)
    secret_rows: list[Gtk.Widget] = []

    grp_backup = Adw.PreferencesGroup(
        title="Cross-Platform Encrypted Backup",
        description="Export or import a portable `.portico-backup.json` envelope between macOS & Linux.",
    )
    backup_path_row = Adw.EntryRow(title="Backup File Path")
    backup_path_row.set_text(str(Path.home() / "portico-vault-backup.json"))
    grp_backup.add(backup_path_row)

    b_actions = Gtk.Box(orientation=Gtk.Orientation.HORIZONTAL, spacing=8, halign=Gtk.Align.END)
    b_actions.set_margin_top(8)
    btn_export = Gtk.Button(label="Export Backup")
    btn_import = Gtk.Button(label="Import Backup")
    b_actions.append(btn_export)
    b_actions.append(btn_import)
    grp_backup.add(b_actions)
    page.add(grp_backup)

    vault_meta = {"initialized": False, "unlocked": False}

    def _reload() -> None:
        def _on_st(st: dict[str, Any]) -> None:
            vault_meta["initialized"] = bool(st.get("initialized"))
            vault_meta["unlocked"] = bool(st.get("unlocked"))
            if not vault_meta["initialized"]:
                state_row.set_title("Vault Not Initialized")
                btn_init_unlock.set_label("Initialize Vault")
                btn_lock.set_sensitive(False)
            elif vault_meta["unlocked"]:
                state_row.set_title(f"Vault Unlocked ({st.get('secret_count', 0)} secret(s))")
                btn_init_unlock.set_label("Unlocked")
                btn_lock.set_sensitive(True)
                _load_secrets()
            else:
                state_row.set_title("Vault Locked")
                btn_init_unlock.set_label("Unlock Vault")
                btn_lock.set_sensitive(False)
            on_status_changed()

        client.call_async("vault.status", {}, on_success=_on_st, on_error=lambda e: state_row.set_title(str(e)))

    def _load_secrets() -> None:
        def _render(items: list[dict[str, Any]]) -> None:
            for r in secret_rows:
                grp_secrets.remove(r)
            secret_rows.clear()
            if not items:
                r = Adw.ActionRow(title="No secrets stored yet")
                grp_secrets.add(r)
                secret_rows.append(r)
                return
            for item in items:
                sid = item.get("id", "")
                r = Adw.ActionRow(
                    title=item.get("name", "secret"),
                    subtitle=f"{item.get('kind', 'key')} · {sid[:8]}",
                )
                del_btn = Gtk.Button(icon_name="user-trash-symbolic")
                del_btn.add_css_class("flat")
                del_btn.set_valign(Gtk.Align.CENTER)
                del_btn.connect(
                    "clicked",
                    lambda _b, q=sid, n=item.get("name", ""): client.call_async(
                        "vault.delete_secret",
                        {"query": q},
                        on_success=lambda _r: (on_toast(f"Deleted secret '{n}'"), _reload()),
                        on_error=lambda e: on_toast(f"Delete failed: {e}"),
                    ),
                )
                r.add_suffix(del_btn)
                grp_secrets.add(r)
                secret_rows.append(r)

        client.call_async("vault.list", {}, on_success=_render, on_error=lambda _e: None)

    def _on_init_or_unlock(_b: Gtk.Button) -> None:
        pw = pass_row.get_text().strip()
        if not pw:
            pw, backend = keystore.load_or_create_key()
            on_toast(f"Using device key from {backend}")
        method = "vault.init" if not vault_meta["initialized"] else "vault.unlock"
        client.call_async(
            method,
            {"passphrase": pw},
            on_success=lambda _r: (on_toast("Vault ready"), _reload()),
            on_error=lambda err: on_toast(f"{method} failed: {err}"),
        )

    btn_init_unlock.connect("clicked", _on_init_or_unlock)
    btn_lock.connect(
        "clicked",
        lambda _b: client.call_async(
            "vault.lock",
            {},
            on_success=lambda _r: (on_toast("Vault locked"), _reload()),
            on_error=lambda err: on_toast(f"Lock failed: {err}"),
        ),
    )
    def _export_backup(_b: Gtk.Button) -> None:
        out_path = Path(backup_path_row.get_text().strip()).expanduser()
        pw = pass_row.get_text().strip()
        if not pw:
            on_toast("Enter a backup passphrase in the field above to encrypt the export")
            return

        def _write(res: dict[str, Any]) -> None:
            env_json = res.get("envelope_json") or ""
            out_path.parent.mkdir(parents=True, exist_ok=True)
            out_path.write_text(env_json, encoding="utf-8")
            on_toast(f"Exported encrypted backup ({res.get('secret_count', 0)} secrets) -> {out_path}")

        client.call_async(
            "vault.export_backup",
            {"passphrase": pw, "include_hosts": True},
            on_success=_write,
            on_error=lambda err: on_toast(f"Export failed: {err}"),
        )

    def _import_backup(_b: Gtk.Button) -> None:
        in_path = Path(backup_path_row.get_text().strip()).expanduser()
        pw = pass_row.get_text().strip()
        if not in_path.is_file():
            on_toast(f"Backup file not found: {in_path}")
            return
        if not pw:
            on_toast("Enter the backup passphrase in the field above")
            return
        env_json = in_path.read_text(encoding="utf-8")
        client.call_async(
            "vault.import_backup",
            {"envelope_json": env_json, "passphrase": pw, "merge": True},
            on_success=lambda res: (
                on_toast(
                    f"Imported {res.get('imported_secrets', 0)} secret(s), {res.get('imported_hosts', 0)} host(s)"
                ),
                _reload(),
            ),
            on_error=lambda err: on_toast(f"Import failed: {err}"),
        )

    btn_export.connect("clicked", _export_backup)
    btn_import.connect("clicked", _import_backup)

    _reload()
    dlg.present(parent)
