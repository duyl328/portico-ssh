"""SFTP remote file manager view with sorted listing, uploads, downloads, and transfer strip."""

from __future__ import annotations

import os
import posixpath
import subprocess
import tempfile
from pathlib import Path
from typing import Any, Callable

import gi

gi.require_version("Gtk", "4.0")
gi.require_version("Adw", "1")
from gi.repository import Adw, Gio, Gtk, Pango  # type: ignore[import-untyped]

from portico_linux.daemon import DaemonClient
from portico_linux.local_watcher import LocalEditWatcher
from portico_linux.models import format_bytes, format_speed, sort_remote_entries


class RemoteFilesView(Gtk.Box):
    """Lightweight no-preview remote SFTP browser backed by `porticod`."""

    def __init__(
        self,
        client: DaemonClient,
        on_toast: Callable[[str], None],
        on_open_terminal_here: Callable[[str], None],
    ) -> None:
        super().__init__(orientation=Gtk.Orientation.VERTICAL, spacing=0)
        self._client = client
        self._on_toast = on_toast
        self._on_open_terminal_here = on_open_terminal_here
        self._watcher = LocalEditWatcher(client, on_toast=on_toast)
        self._host: dict[str, Any] | None = None
        self._current_path: str = "."
        self._entries: list[dict[str, Any]] = []
        self._show_hidden = False
        self._transfers: list[dict[str, Any]] = []

        # Path & action bar
        bar = Gtk.Box(orientation=Gtk.Orientation.HORIZONTAL, spacing=6)
        bar.set_margin_top(10)
        bar.set_margin_bottom(10)
        bar.set_margin_start(12)
        bar.set_margin_end(12)

        btn_up = Gtk.Button(icon_name="go-up-symbolic")
        btn_up.set_tooltip_text("Parent Directory")
        btn_up.connect("clicked", lambda _b: self._go_up())
        bar.append(btn_up)

        btn_home = Gtk.Button(icon_name="user-home-symbolic")
        btn_home.set_tooltip_text("Remote Home")
        btn_home.connect("clicked", lambda _b: self.navigate("."))
        bar.append(btn_home)

        self._path_entry = Gtk.Entry()
        self._path_entry.set_hexpand(True)
        self._path_entry.add_css_class("portico-mono")
        self._path_entry.set_placeholder_text("/remote/path")
        self._path_entry.connect("activate", lambda e: self.navigate(e.get_text().strip() or "."))
        bar.append(self._path_entry)

        self._hidden_toggle = Gtk.ToggleButton(icon_name="view-reveal-symbolic")
        self._hidden_toggle.set_tooltip_text("Show Hidden Files")
        self._hidden_toggle.connect("toggled", self._on_toggle_hidden)
        bar.append(self._hidden_toggle)

        btn_search = Gtk.Button(icon_name="edit-find-symbolic")
        btn_search.set_tooltip_text("Search Remote Filenames")
        btn_search.connect("clicked", lambda _b: self._prompt_search())
        bar.append(btn_search)

        btn_mkdir = Gtk.Button(icon_name="folder-new-symbolic")
        btn_mkdir.set_tooltip_text("New Remote Folder")
        btn_mkdir.connect("clicked", lambda _b: self._prompt_mkdir())
        bar.append(btn_mkdir)

        btn_upload = Gtk.Button(icon_name="document-send-symbolic")
        btn_upload.set_tooltip_text("Upload Local File")
        btn_upload.connect("clicked", lambda _b: self._pick_upload_file())
        bar.append(btn_upload)

        btn_term = Gtk.Button(icon_name="utilities-terminal-symbolic")
        btn_term.set_tooltip_text("Open Terminal in This Directory")
        btn_term.connect("clicked", lambda _b: self._on_open_terminal_here(self._current_path))
        bar.append(btn_term)

        btn_refresh = Gtk.Button(icon_name="view-refresh-symbolic")
        btn_refresh.set_tooltip_text("Refresh Directory")
        btn_refresh.connect("clicked", lambda _b: self.refresh())
        bar.append(btn_refresh)

        self.append(bar)
        self.append(Gtk.Separator(orientation=Gtk.Orientation.HORIZONTAL))

        # File list
        scrolled = Gtk.ScrolledWindow()
        scrolled.set_vexpand(True)
        self._list = Gtk.ListBox()
        self._list.set_selection_mode(Gtk.SelectionMode.SINGLE)
        self._list.connect("row-activated", self._on_row_activated)
        scrolled.set_child(self._list)
        self.append(scrolled)

        # Status & Transfer strip
        self.append(Gtk.Separator(orientation=Gtk.Orientation.HORIZONTAL))
        strip = Gtk.Box(orientation=Gtk.Orientation.HORIZONTAL, spacing=10)
        strip.set_margin_top(6)
        strip.set_margin_bottom(6)
        strip.set_margin_start(12)
        strip.set_margin_end(12)

        self._status_lbl = Gtk.Label(label="Select a host to browse remote files")
        self._status_lbl.add_css_class("dim-label")
        self._status_lbl.add_css_class("portico-mono")
        self._status_lbl.set_halign(Gtk.Align.START)
        self._status_lbl.set_hexpand(True)
        strip.append(self._status_lbl)

        self._transfer_btn = Gtk.Button(label="Transfers")
        self._transfer_btn.add_css_class("flat")
        self._transfer_btn.connect("clicked", lambda _b: self._open_transfer_queue_dialog())
        strip.append(self._transfer_btn)

        self._transfer_lbl = Gtk.Label(label="")
        self._transfer_lbl.add_css_class("portico-pill")
        self._transfer_lbl.add_css_class("portico-pill-accent")
        self._transfer_lbl.set_visible(False)
        strip.append(self._transfer_lbl)
        self.append(strip)

    def set_host(self, host: dict[str, Any] | None, initial_path: str | None = None) -> None:
        changed = (self._host or {}).get("id") != (host or {}).get("id")
        self._host = host
        if host is None:
            self._entries = []
            self._render_entries()
            self._status_lbl.set_label("Select a host to browse remote files")
            return
        if changed or initial_path:
            work_dir = initial_path or ((host.get("profile") or {}).get("work_dir")) or "."
            self.navigate(work_dir)

    def navigate(self, path: str) -> None:
        if not self._host:
            return
        self._current_path = path
        self._path_entry.set_text(path)
        self._status_lbl.set_label(f"Loading {path}…")
        self._client.call_async(
            "sftp.list",
            {"host": self._host["id"], "path": path},
            on_success=self._on_list_loaded,
            on_error=lambda err: (
                self._status_lbl.set_label(f"Error: {err}"),
                self._on_toast(f"SFTP list failed: {err}"),
            ),
        )

    def refresh(self) -> None:
        self.navigate(self._current_path)
        self.refresh_transfers()

    def refresh_transfers(self) -> None:
        self._client.call_async(
            "transfer.list",
            {},
            on_success=self._on_transfers_loaded,
            on_error=lambda _e: None,
        )

    def poll_local_edits(self) -> None:
        self._watcher.poll_once()

    def _on_transfers_loaded(self, jobs: list[dict[str, Any]]) -> None:
        self._transfers = jobs or []
        active = [j for j in self._transfers if j.get("status") in ("running", "queued")]
        self._transfer_btn.set_label(
            f"Transfers ({len(active)} active)" if active else f"Transfers ({len(self._transfers)})"
        )
        if not active:
            self._transfer_lbl.set_visible(False)
            return
        j = active[0]
        total = max(1, int(j.get("total_bytes") or 1))
        done = int(j.get("completed_bytes") or 0)
        pct = min(100, int(done * 100 / total))
        spd = format_speed(j.get("speed_bytes_per_sec"))
        self._transfer_lbl.set_label(f"{j.get('file_name', 'transfer')} · {pct}% · {spd}")
        self._transfer_lbl.set_visible(True)

    def _on_list_loaded(self, result: dict[str, Any]) -> None:
        resolved = result.get("path") or self._current_path
        self._current_path = resolved
        self._path_entry.set_text(resolved)
        self._entries = result.get("entries") or []
        self._render_entries()

    def _on_toggle_hidden(self, btn: Gtk.ToggleButton) -> None:
        self._show_hidden = btn.get_active()
        self._render_entries()

    def _render_entries(self) -> None:
        while True:
            row = self._list.get_first_child()
            if row is None:
                break
            self._list.remove(row)

        visible = sort_remote_entries(self._entries, show_hidden=self._show_hidden)
        hidden_count = len(self._entries) - len(visible)
        suffix = f" ({hidden_count} hidden)" if hidden_count > 0 else ""
        self._status_lbl.set_label(f"{len(visible)} items{suffix} · {self._current_path}")

        for entry in visible:
            row = Gtk.ListBoxRow()
            row._entry = entry  # type: ignore[attr-defined]
            box = Gtk.Box(orientation=Gtk.Orientation.HORIZONTAL, spacing=10)
            box.set_margin_top(6)
            box.set_margin_bottom(6)
            box.set_margin_start(12)
            box.set_margin_end(12)

            icon_name = (
                "folder-symbolic"
                if entry.get("is_dir")
                else ("emblem-symbolic-link" if entry.get("is_symlink") else "text-x-generic-symbolic")
            )
            box.append(Gtk.Image.new_from_icon_name(icon_name))

            name_lbl = Gtk.Label(label=entry.get("name") or "")
            name_lbl.set_halign(Gtk.Align.START)
            name_lbl.set_hexpand(True)
            name_lbl.set_ellipsize(Pango.EllipsizeMode.END)
            box.append(name_lbl)

            perm_lbl = Gtk.Label(label=entry.get("permissions") or "")
            perm_lbl.add_css_class("dim-label")
            perm_lbl.add_css_class("portico-mono")
            box.append(perm_lbl)

            size_text = "—" if entry.get("is_dir") else format_bytes(entry.get("size_bytes"))
            size_lbl = Gtk.Label(label=size_text)
            size_lbl.add_css_class("dim-label")
            size_lbl.add_css_class("portico-mono")
            size_lbl.set_width_chars(10)
            size_lbl.set_xalign(1.0)
            box.append(size_lbl)

            if not entry.get("is_dir"):
                btn_dl = Gtk.Button(icon_name="folder-download-symbolic")
                btn_dl.add_css_class("flat")
                btn_dl.set_tooltip_text("Download & Open with System App")
                btn_dl.connect("clicked", lambda _b, e=entry: self._download_and_open(e))
                box.append(btn_dl)

            btn_ren = Gtk.Button(icon_name="document-edit-symbolic")
            btn_ren.add_css_class("flat")
            btn_ren.set_tooltip_text("Rename")
            btn_ren.connect("clicked", lambda _b, e=entry: self._prompt_rename(e))
            box.append(btn_ren)

            btn_del = Gtk.Button(icon_name="user-trash-symbolic")
            btn_del.add_css_class("flat")
            btn_del.set_tooltip_text("Delete Remote Item")
            btn_del.connect("clicked", lambda _b, e=entry: self._confirm_delete(e))
            box.append(btn_del)

            row.set_child(box)
            self._list.append(row)

    def _go_up(self) -> None:
        parent = posixpath.dirname(self._current_path.rstrip("/")) or "/"
        self.navigate(parent)

    def _on_row_activated(self, _lb: Gtk.ListBox, row: Gtk.ListBoxRow) -> None:
        entry = getattr(row, "_entry", None)
        if not entry:
            return
        if entry.get("is_dir"):
            self.navigate(entry.get("path") or posixpath.join(self._current_path, entry["name"]))
        else:
            self._download_and_open(entry)

    def _download_and_open(self, entry: dict[str, Any]) -> None:
        if not self._host:
            return
        tmp_dir = Path(tempfile.gettempdir()) / "portico-downloads" / self._host["name"]
        tmp_dir.mkdir(parents=True, exist_ok=True)
        remote_path = entry.get("path") or posixpath.join(self._current_path, entry["name"])
        self._on_toast(f"Downloading {entry['name']}…")
        self._client.call_async(
            "transfer.download",
            {
                "host": self._host["id"],
                "remote_path": remote_path,
                "local_dir": str(tmp_dir),
                "conflict_policy": "overwrite",
            },
            on_success=lambda job: self._watch_and_open(job, tmp_dir / entry["name"]),
            on_error=lambda err: self._on_toast(f"Download failed: {err}"),
        )

    def _watch_and_open(self, job: dict[str, Any], local_target: Path) -> None:
        self._on_toast(f"Opened {local_target.name} locally (auto-sync enabled on save)")
        self.refresh_transfers()
        if self._host:
            remote_path = job.get("source_path") or posixpath.join(self._current_path, local_target.name)
            self._watcher.track(self._host["id"], self._host["name"], remote_path, local_target)
        if local_target.exists():
            try:
                subprocess.Popen(["xdg-open", str(local_target)], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
            except OSError:
                pass

    def _prompt_rename(self, entry: dict[str, Any]) -> None:
        if not self._host:
            return
        old_path = entry.get("path") or posixpath.join(self._current_path, entry["name"])
        dlg = Adw.AlertDialog(heading="Rename Item", body=old_path)
        inp = Gtk.Entry(text=entry.get("name") or "")
        dlg.set_extra_child(inp)
        dlg.add_response("cancel", "Cancel")
        dlg.add_response("rename", "Rename")
        dlg.set_response_appearance("rename", Adw.ResponseAppearance.SUGGESTED)

        def _resp(_d: Adw.AlertDialog, choice: str) -> None:
            if choice != "rename" or not self._host:
                return
            new_name = inp.get_text().strip()
            if not new_name or new_name == entry.get("name"):
                return
            new_path = posixpath.join(posixpath.dirname(old_path), new_name)
            self._client.call_async(
                "sftp.rename",
                {"host": self._host["id"], "old_path": old_path, "new_path": new_path},
                on_success=lambda _r: (self._on_toast(f"Renamed -> {new_name}"), self.refresh()),
                on_error=lambda err: self._on_toast(f"Rename failed: {err}"),
            )

        dlg.connect("response", _resp)
        root = self.get_root()
        dlg.present(root if isinstance(root, Gtk.Widget) else None)

    def _prompt_search(self) -> None:
        if not self._host:
            return
        dlg = Adw.AlertDialog(heading="Search Remote Files", body=f"Search recursively under {self._current_path}")
        inp = Gtk.Entry(placeholder_text="Filename pattern (e.g. Cargo.toml or *.rs)")
        dlg.set_extra_child(inp)
        dlg.add_response("cancel", "Cancel")
        dlg.add_response("search", "Search")
        dlg.set_response_appearance("search", Adw.ResponseAppearance.SUGGESTED)

        def _resp(_d: Adw.AlertDialog, choice: str) -> None:
            if choice != "search" or not self._host:
                return
            q = inp.get_text().strip()
            if not q:
                return
            self._status_lbl.set_label(f"Searching '{q}' under {self._current_path}…")
            self._client.call_async(
                "sftp.search",
                {"host": self._host["id"], "root_path": self._current_path, "query": q, "regex": False},
                on_success=lambda res: (
                    setattr(self, "_entries", res.get("matches") or []),
                    self._render_entries(),
                    self._on_toast(f"Found {len(res.get('matches') or [])} match(es) for '{q}'"),
                ),
                on_error=lambda err: self._on_toast(f"Search failed: {err}"),
            )

        dlg.connect("response", _resp)
        root = self.get_root()
        dlg.present(root if isinstance(root, Gtk.Widget) else None)

    def _open_transfer_queue_dialog(self) -> None:
        dlg = Adw.Dialog(title="Transfer Queue")
        dlg.set_content_width(520)
        dlg.set_content_height(420)
        tv = Adw.ToolbarView()
        hb = Adw.HeaderBar()
        btn_clear = Gtk.Button(label="Clear Finished")
        btn_clear.connect(
            "clicked",
            lambda _b: self._client.call_async(
                "transfer.clear_finished",
                {},
                on_success=lambda _r: (self.refresh_transfers(), dlg.close()),
                on_error=lambda err: self._on_toast(str(err)),
            ),
        )
        hb.pack_end(btn_clear)
        tv.add_top_bar(hb)

        page = Adw.PreferencesPage()
        grp = Adw.PreferencesGroup(title=f"Background Transfers ({len(self._transfers)})")
        if not self._transfers:
            grp.add(Adw.ActionRow(title="No transfers in queue"))
        else:
            for j in self._transfers[:20]:
                jid = j.get("id", "")
                st = j.get("status")
                st_str = st if isinstance(st, str) else next(iter(st.keys()), "failed") if isinstance(st, dict) else "unknown"
                sub = f"{st_str} · {format_bytes(j.get('completed_bytes'))}/{format_bytes(j.get('total_bytes'))}"
                row = Adw.ActionRow(title=j.get("file_name", "transfer"), subtitle=sub)
                if st_str == "running":
                    bp = Gtk.Button(label="Pause")
                    bp.add_css_class("flat")
                    bp.set_valign(Gtk.Align.CENTER)
                    bp.connect("clicked", lambda _b, x=jid: self._client.call_async("transfer.pause", {"id": x}, lambda _r: self.refresh_transfers()))
                    row.add_suffix(bp)
                elif st_str in ("paused", "failed"):
                    br = Gtk.Button(label="Resume")
                    br.add_css_class("flat")
                    br.set_valign(Gtk.Align.CENTER)
                    br.connect("clicked", lambda _b, x=jid: self._client.call_async("transfer.resume", {"id": x}, lambda _r: self.refresh_transfers()))
                    row.add_suffix(br)
                grp.add(row)
        page.add(grp)
        tv.set_content(page)
        dlg.set_child(tv)
        root = self.get_root()
        dlg.present(root if isinstance(root, Gtk.Widget) else None)

    def _pick_upload_file(self) -> None:
        if not self._host:
            return
        dialog = Gtk.FileDialog(title="Select File to Upload")
        root = self.get_root()
        parent = root if isinstance(root, Gtk.Window) else None
        dialog.open(parent, None, self._on_upload_file_chosen)

    def _on_upload_file_chosen(self, dialog: Gtk.FileDialog, result: Gio.AsyncResult) -> None:
        try:
            gfile = dialog.open_finish(result)
        except Exception:
            return
        if not gfile or not self._host:
            return
        local_path = gfile.get_path()
        if not local_path:
            return
        self._on_toast(f"Uploading {os.path.basename(local_path)}…")
        self._client.call_async(
            "transfer.upload",
            {
                "host": self._host["id"],
                "local_path": local_path,
                "remote_dir": self._current_path,
                "conflict_policy": "overwrite",
            },
            on_success=lambda _job: (
                self._on_toast(f"Started upload: {os.path.basename(local_path)}"),
                self.refresh(),
            ),
            on_error=lambda err: self._on_toast(f"Upload failed: {err}"),
        )

    def _prompt_mkdir(self) -> None:
        if not self._host:
            return
        dlg = Adw.AlertDialog(heading="New Remote Folder", body=f"Create inside {self._current_path}")
        entry = Gtk.Entry()
        entry.set_placeholder_text("folder-name")
        dlg.set_extra_child(entry)
        dlg.add_response("cancel", "Cancel")
        dlg.add_response("create", "Create")
        dlg.set_response_appearance("create", Adw.ResponseAppearance.SUGGESTED)
        dlg.set_default_response("create")

        def _on_resp(_d: Adw.AlertDialog, resp: str) -> None:
            if resp != "create" or not self._host:
                return
            name = entry.get_text().strip()
            if not name:
                return
            target = posixpath.join(self._current_path, name)
            self._client.call_async(
                "sftp.mkdir",
                {"host": self._host["id"], "path": target},
                on_success=lambda _r: (self._on_toast(f"Created {name}"), self.refresh()),
                on_error=lambda err: self._on_toast(f"mkdir failed: {err}"),
            )

        dlg.connect("response", _on_resp)
        root = self.get_root()
        dlg.present(root if isinstance(root, Gtk.Widget) else None)

    def _confirm_delete(self, entry: dict[str, Any]) -> None:
        if not self._host:
            return
        remote_path = entry.get("path") or posixpath.join(self._current_path, entry["name"])
        dlg = Adw.AlertDialog(
            heading=f"Delete '{entry['name']}'?",
            body=f"This permanently deletes {remote_path} on {self._host['name']}.",
        )
        dlg.add_response("cancel", "Cancel")
        dlg.add_response("delete", "Delete")
        dlg.set_response_appearance("delete", Adw.ResponseAppearance.DESTRUCTIVE)

        def _on_resp(_d: Adw.AlertDialog, resp: str) -> None:
            if resp != "delete" or not self._host:
                return
            self._client.call_async(
                "sftp.delete",
                {"host": self._host["id"], "paths": [remote_path]},
                on_success=lambda _r: (self._on_toast(f"Deleted {entry['name']}"), self.refresh()),
                on_error=lambda err: self._on_toast(f"Delete failed: {err}"),
            )

        dlg.connect("response", _on_resp)
        root = self.get_root()
        dlg.present(root if isinstance(root, Gtk.Widget) else None)
