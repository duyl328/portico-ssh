"""Native VTE4 embedded terminal view with zero-disk Portico injection + external fallback."""

from __future__ import annotations

import os
from typing import Any, Callable

import gi

gi.require_version("Gtk", "4.0")
gi.require_version("Adw", "1")
from gi.repository import Adw, GLib, Gtk  # type: ignore[import-untyped]

from portico_linux.daemon import DaemonClient


def _try_load_vte4():
    """Load native GTK4 VTE (Vte 3.91) when gir1.2-vte-3.91 is installed."""
    try:
        gi.require_version("Vte", "3.91")
        from gi.repository import Vte  # type: ignore[import-untyped]

        return Vte
    except Exception:
        return None


VTE4 = _try_load_vte4()


class TerminalView(Gtk.Box):
    """Embedded VTE4 SSH terminal (when available) + external terminal + quick command runner."""

    def __init__(
        self,
        client: DaemonClient,
        on_toast: Callable[[str], None],
    ) -> None:
        super().__init__(orientation=Gtk.Orientation.VERTICAL, spacing=0)
        self._client = client
        self._on_toast = on_toast
        self._host: dict[str, Any] | None = None
        self._vte_term = None

        # Top toolbar
        bar = Gtk.Box(orientation=Gtk.Orientation.HORIZONTAL, spacing=8)
        bar.set_margin_top(10)
        bar.set_margin_bottom(10)
        bar.set_margin_start(14)
        bar.set_margin_end(14)

        self._status_lbl = Gtk.Label(label="Select a host to connect")
        self._status_lbl.add_css_class("heading")
        self._status_lbl.set_halign(Gtk.Align.START)
        self._status_lbl.set_hexpand(True)
        bar.append(self._status_lbl)

        self._mode_badge = Gtk.Label(
            label="VTE4 Native" if VTE4 is not None else "External + Quick Shell"
        )
        self._mode_badge.add_css_class("portico-pill")
        self._mode_badge.add_css_class("portico-pill-accent")
        bar.append(self._mode_badge)

        self._btn_connect = Gtk.Button(label="Connect Embedded" if VTE4 else "Launch External Terminal")
        self._btn_connect.add_css_class("suggested-action")
        self._btn_connect.connect("clicked", lambda _b: self.connect_current_host())
        bar.append(self._btn_connect)

        if VTE4 is not None:
            btn_ext = Gtk.Button(label="External Terminal")
            btn_ext.connect("clicked", lambda _b: self.launch_external_terminal())
            bar.append(btn_ext)

        self.append(bar)
        self.append(Gtk.Separator(orientation=Gtk.Orientation.HORIZONTAL))

        if VTE4 is not None:
            self._vte_term = VTE4.Terminal()
            self._vte_term.set_vexpand(True)
            self._vte_term.set_hexpand(True)
            self._vte_term.set_scrollback_lines(10000)
            self.append(self._vte_term)
        else:
            self._build_fallback_console()

    def _build_fallback_console(self) -> None:
        body = Gtk.Box(orientation=Gtk.Orientation.VERTICAL, spacing=12)
        body.set_margin_top(14)
        body.set_margin_bottom(14)
        body.set_margin_start(14)
        body.set_margin_end(14)
        body.set_vexpand(True)

        banner = Adw.Banner(
            title="Native VTE4 typelib (gir1.2-vte-3.91) not installed — using External Terminal + Portico Quick Shell."
        )
        banner.set_revealed(True)
        banner.set_button_label("Open System Terminal")
        banner.connect("button-clicked", lambda _b: self.launch_external_terminal())
        body.append(banner)

        # Quick command input row
        cmd_row = Gtk.Box(orientation=Gtk.Orientation.HORIZONTAL, spacing=8)
        self._cmd_entry = Gtk.Entry()
        self._cmd_entry.set_placeholder_text("Run remote command via Portico SSH pool (e.g. uname -a, nvidia-smi, docker ps)…")
        self._cmd_entry.set_hexpand(True)
        self._cmd_entry.add_css_class("portico-mono")
        self._cmd_entry.connect("activate", lambda _e: self._run_quick_cmd())
        cmd_row.append(self._cmd_entry)

        run_btn = Gtk.Button(label="Run")
        run_btn.add_css_class("suggested-action")
        run_btn.connect("clicked", lambda _b: self._run_quick_cmd())
        cmd_row.append(run_btn)
        body.append(cmd_row)

        # Output buffer
        scrolled = Gtk.ScrolledWindow()
        scrolled.set_vexpand(True)
        self._output_view = Gtk.TextView()
        self._output_view.set_editable(False)
        self._output_view.set_monospace(True)
        self._output_view.set_wrap_mode(Gtk.WrapMode.WORD_CHAR)
        self._output_view.add_css_class("portico-terminal-output")
        self._output_buf = self._output_view.get_buffer()
        scrolled.set_child(self._output_view)
        body.append(scrolled)
        self.append(body)

    def set_host(self, host: dict[str, Any] | None) -> None:
        self._host = host
        if host is None:
            self._status_lbl.set_label("Select a host to connect")
            self._btn_connect.set_sensitive(False)
        else:
            self._status_lbl.set_label(f"SSH Session — {host.get('name')}")
            self._btn_connect.set_sensitive(True)

    def connect_current_host(self) -> None:
        if not self._host:
            return
        if VTE4 is None:
            self.launch_external_terminal()
            return
        host_name = self._host["name"]
        self._status_lbl.set_label(f"Preparing zero-disk session for {host_name}…")
        self._client.call_async(
            "host.connect_plan",
            {"host": self._host["id"]},
            on_success=self._spawn_in_vte,
            on_error=lambda err: self._on_toast(f"Connect plan failed: {err}"),
        )

    def _spawn_in_vte(self, plan: dict[str, Any]) -> None:
        if self._vte_term is None:
            return
        env_map = dict(os.environ)
        if plan.get("agent_socket"):
            env_map["SSH_AUTH_SOCK"] = plan["agent_socket"]
        if plan.get("askpass_token"):
            env_map["PORTICO_ASKPASS_TOKEN"] = plan["askpass_token"]
            env_map["PORTICO_DATA_DIR"] = str(self._client.data_dir)
            env_map["PORTICO_SOCKET"] = self._client.socket_path
            env_map["SSH_ASKPASS_REQUIRE"] = "force"
            env_map["DISPLAY"] = env_map.get("DISPLAY") or "portico:0"

        envv = [f"{k}={v}" for k, v in env_map.items()]
        argv = ["ssh", *(plan.get("ssh_args") or [])]
        self._vte_term.spawn_async(
            VTE4.PtyFlags.DEFAULT,
            os.path.expanduser("~"),
            argv,
            envv,
            GLib.SpawnFlags.SEARCH_PATH,
            None,
            None,
            -1,
            None,
            None,
        )
        ep = plan.get("endpoint") or {}
        self._status_lbl.set_label(
            f"Connected: {plan.get('host_name')} ({ep.get('label', '')} · {ep.get('address', '')})"
        )

    def launch_external_terminal(self, working_dir: str | None = None) -> None:
        if not self._host:
            return
        params: dict[str, Any] = {"host": self._host["id"], "terminal": "auto"}
        if working_dir:
            params["working_dir"] = working_dir
        self._client.call_async(
            "host.launch_terminal",
            params,
            on_success=lambda res: self._on_toast(
                f"Opened {res.get('terminal_used', 'terminal')} -> {res.get('host_name', '')}"
            ),
            on_error=lambda err: self._on_toast(f"Terminal launch failed: {err}"),
        )

    def _run_quick_cmd(self) -> None:
        if not self._host or not hasattr(self, "_cmd_entry"):
            return
        cmd = self._cmd_entry.get_text().strip()
        if not cmd:
            return
        self._append_output(f"$ {cmd}\n")
        self._cmd_entry.set_text("")

        def _on_ok(resp: dict[str, Any]) -> None:
            status = resp.get("status")
            if status == "pending_approval":
                self._append_output(
                    f"[Approval required ({resp.get('risk')})]: {resp.get('reason')}\n"
                    f"Open the AI & Approvals tab to approve id {resp.get('approval_id')}.\n\n"
                )
                return
            lines = resp.get("lines") or []
            if lines:
                self._append_output("\n".join(lines) + "\n")
            self._append_output(f"[exit={resp.get('exit_code')}]\n\n")

        self._client.call_async(
            "ai.exec",
            {
                "host": self._host["id"],
                "command": cmd,
                "raw": True,
                "max_lines": 120,
                "sample_secs": 30,
                "source": "linux-gtk4-shell",
            },
            on_success=_on_ok,
            on_error=lambda err: self._append_output(f"[error] {err}\n\n"),
            timeout=35.0,
        )

    def _append_output(self, text: str) -> None:
        end_iter = self._output_buf.get_end_iter()
        self._output_buf.insert(end_iter, text)
