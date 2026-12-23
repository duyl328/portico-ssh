"""Atomic Commands, Playbooks, and Custom Safety Policy Rules CRUD widgets for Linux GTK4."""

from __future__ import annotations

import re
from typing import Any, Callable

import gi

gi.require_version("Gtk", "4.0")
gi.require_version("Adw", "1")
from gi.repository import Adw, Gtk  # type: ignore[import-untyped]

from portico_linux.daemon import DaemonClient

RISK_LEVELS = [
    ("read_only", "L1 Read-Only"),
    ("controlled", "L2 Controlled"),
    ("high_risk", "L3 High-Risk"),
]


class CommandsPolicySection(Gtk.Box):
    """Composable GTK4 section managing Atomic Commands, Playbooks, and Custom Policy Rules."""

    def __init__(
        self,
        client: DaemonClient,
        on_toast: Callable[[str], None],
        on_refresh_all: Callable[[], None],
    ) -> None:
        super().__init__(orientation=Gtk.Orientation.VERTICAL, spacing=16)
        self._client = client
        self._on_toast = on_toast
        self._on_refresh_all = on_refresh_all
        self._host: dict[str, Any] | None = None
        self._commands: list[dict[str, Any]] = []
        self._playbooks: list[dict[str, Any]] = []
        self._policies: list[dict[str, Any]] = []

    def set_host(self, host: dict[str, Any] | None) -> None:
        self._host = host

    def update_data(
        self,
        commands: list[dict[str, Any]],
        playbooks: list[dict[str, Any]],
        policies: list[dict[str, Any]],
    ) -> None:
        self._commands = commands
        self._playbooks = playbooks
        self._policies = policies
        self._rebuild()

    def _clear(self) -> None:
        while True:
            child = self.get_first_child()
            if child is None:
                break
            self.remove(child)

    def _rebuild(self) -> None:
        self._clear()

        # 1. Atomic Commands CRUD
        cmd_group = Adw.PreferencesGroup(
            title=f"Saved Atomic Commands ({len(self._commands)})",
            description="Reusable parameterized recipes shared by humans and AI agents.",
        )
        btn_add_cmd = Gtk.Button(label="+ Add Command")
        btn_add_cmd.add_css_class("suggested-action")
        btn_add_cmd.connect("clicked", lambda _b: self._open_command_dialog(None))
        cmd_group.set_header_suffix(btn_add_cmd)

        if not self._commands:
            cmd_group.add(
                Adw.ActionRow(
                    title="No saved atomic commands yet",
                    subtitle="Click '+ Add Command' to save a reusable command template.",
                )
            )
        else:
            for c in self._commands:
                cid = c.get("id", "")
                cname = c.get("name", "cmd")
                raw_desc = (c.get("description") or "").strip()
                tmpl = (c.get("command_template") or "").strip()
                subtitle = f"{raw_desc} · {tmpl}" if (raw_desc and tmpl and raw_desc != tmpl) else (raw_desc or tmpl)
                risk = str(c.get("risk_level", "read_only")).upper()
                row = Adw.ActionRow(title=f"{cname} [{risk}]", subtitle=subtitle)

                btn_run = Gtk.Button(label="Run")
                btn_run.set_valign(Gtk.Align.CENTER)
                btn_run.set_sensitive(self._host is not None)
                btn_run.connect("clicked", lambda _b, item=c: self._run_command_or_prompt(item))
                row.add_suffix(btn_run)

                btn_edit = Gtk.Button(label="Edit")
                btn_edit.add_css_class("flat")
                btn_edit.set_valign(Gtk.Align.CENTER)
                btn_edit.connect("clicked", lambda _b, item=c: self._open_command_dialog(item))
                row.add_suffix(btn_edit)

                btn_del = Gtk.Button(icon_name="user-trash-symbolic")
                btn_del.add_css_class("flat")
                btn_del.add_css_class("destructive-action")
                btn_del.set_valign(Gtk.Align.CENTER)
                btn_del.connect("clicked", lambda _b, q=cid: self._remove_command(q))
                row.add_suffix(btn_del)
                cmd_group.add(row)
        self.append(cmd_group)

        # 2. Playbooks CRUD
        pb_group = Adw.PreferencesGroup(
            title=f"Composed Playbooks ({len(self._playbooks)})",
            description="Chain multiple atomic commands into sequential one-click workflows.",
        )
        btn_add_pb = Gtk.Button(label="+ Add Playbook")
        btn_add_pb.set_sensitive(len(self._commands) > 0)
        btn_add_pb.connect("clicked", lambda _b: self._open_playbook_dialog())
        pb_group.set_header_suffix(btn_add_pb)

        if not self._playbooks:
            pb_group.add(
                Adw.ActionRow(
                    title="No playbooks composed yet",
                    subtitle="Add atomic commands first, then chain them into sequential playbooks.",
                )
            )
        else:
            cmd_by_id = {c.get("id"): c.get("name", "?") for c in self._commands}
            for pb in self._playbooks:
                pid = pb.get("id", "")
                pname = pb.get("name", "playbook")
                steps = pb.get("steps") or []
                step_names = " -> ".join(cmd_by_id.get(s.get("command_id"), "?") for s in steps)
                sub = f"{len(steps)} step(s): {step_names}"
                if pb.get("description"):
                    sub = f"{pb['description']} · {sub}"
                row = Adw.ActionRow(title=pname, subtitle=sub)

                btn_run = Gtk.Button(label="Run")
                btn_run.set_valign(Gtk.Align.CENTER)
                btn_run.set_sensitive(self._host is not None)
                btn_run.connect("clicked", lambda _b, n=pname: self._run_atomic(n, {}))
                row.add_suffix(btn_run)

                btn_del = Gtk.Button(icon_name="user-trash-symbolic")
                btn_del.add_css_class("flat")
                btn_del.add_css_class("destructive-action")
                btn_del.set_valign(Gtk.Align.CENTER)
                btn_del.connect("clicked", lambda _b, q=pid: self._remove_playbook(q))
                row.add_suffix(btn_del)
                pb_group.add(row)
        self.append(pb_group)

        # 3. Custom Safety Policy Rules CRUD
        pol_group = Adw.PreferencesGroup(
            title=f"Custom Safety Policy Rules ({len(self._policies)})",
            description="Override built-in L1/L2/L3 risk classification for custom scripts or hardware.",
        )
        add_box = Gtk.Box(orientation=Gtk.Orientation.HORIZONTAL, spacing=8)
        add_box.set_margin_bottom(8)
        self._pol_pattern = Gtk.Entry(placeholder_text="Pattern (e.g. reset_motor_bus)")
        self._pol_pattern.set_hexpand(True)
        add_box.append(self._pol_pattern)

        self._pol_risk = Gtk.DropDown.new_from_strings([r[1] for r in RISK_LEVELS])
        self._pol_risk.set_selected(2)  # Default L3 High-Risk
        add_box.append(self._pol_risk)

        self._pol_reason = Gtk.Entry(placeholder_text="Reason (optional)")
        self._pol_reason.set_hexpand(True)
        add_box.append(self._pol_reason)

        btn_add_pol = Gtk.Button(label="Add Rule")
        btn_add_pol.add_css_class("suggested-action")
        btn_add_pol.connect("clicked", lambda _b: self._add_policy())
        add_box.append(btn_add_pol)
        pol_group.add(add_box)

        if not self._policies:
            pol_group.add(
                Adw.ActionRow(
                    title="No custom policy rules yet",
                    subtitle="Built-in L1/L2/L3 safety rules are active.",
                )
            )
        else:
            for rule in self._policies:
                rid = rule.get("id", "")
                pat = rule.get("pattern", "")
                risk = str(rule.get("risk_level", "high_risk")).upper()
                reason = rule.get("reason") or "Custom policy override"
                row = Adw.ActionRow(title=f"{pat} [{risk}]", subtitle=reason)
                btn_del = Gtk.Button(icon_name="user-trash-symbolic")
                btn_del.add_css_class("flat")
                btn_del.add_css_class("destructive-action")
                btn_del.set_valign(Gtk.Align.CENTER)
                btn_del.connect("clicked", lambda _b, x=rid: self._remove_policy(x))
                row.add_suffix(btn_del)
                pol_group.add(row)
        self.append(pol_group)

    def _open_command_dialog(self, existing: dict[str, Any] | None) -> None:
        win = Gtk.Window(
            title="Edit Atomic Command" if existing else "New Atomic Command",
            modal=True,
            default_width=480,
        )
        root = self.get_root()
        if isinstance(root, Gtk.Window):
            win.set_transient_for(root)

        box = Gtk.Box(orientation=Gtk.Orientation.VERTICAL, spacing=10)
        box.set_margin_top(16)
        box.set_margin_bottom(16)
        box.set_margin_start(16)
        box.set_margin_end(16)

        e_name = Gtk.Entry(placeholder_text="Command name (e.g. docker-tail)")
        e_desc = Gtk.Entry(placeholder_text="Description")
        e_tpl = Gtk.Entry(placeholder_text="Shell template (e.g. docker logs --tail {{lines}} {{container}})")
        e_tags = Gtk.Entry(placeholder_text="Target tags comma-separated (optional)")
        d_risk = Gtk.DropDown.new_from_strings([r[1] for r in RISK_LEVELS])

        if existing:
            e_name.set_text(existing.get("name", ""))
            e_desc.set_text(existing.get("description", ""))
            e_tpl.set_text(existing.get("command_template", ""))
            e_tags.set_text(", ".join(existing.get("target_tags") or []))
            cur_r = existing.get("risk_level", "read_only")
            d_risk.set_selected(next((i for i, r in enumerate(RISK_LEVELS) if r[0] == cur_r), 0))

        for widget in (e_name, e_desc, e_tpl, d_risk, e_tags):
            box.append(widget)

        btn_row = Gtk.Box(orientation=Gtk.Orientation.HORIZONTAL, spacing=8)
        btn_row.set_halign(Gtk.Align.END)
        btn_cancel = Gtk.Button(label="Cancel")
        btn_cancel.connect("clicked", lambda _b: win.close())
        btn_save = Gtk.Button(label="Save")
        btn_save.add_css_class("suggested-action")

        def _submit(_b: Gtk.Button) -> None:
            name = e_name.get_text().strip()
            tpl = e_tpl.get_text().strip()
            if not name or not tpl:
                self._on_toast("Name and command template are required")
                return
            idx = d_risk.get_selected()
            risk = RISK_LEVELS[idx][0] if idx < len(RISK_LEVELS) else "read_only"
            tags = [t.strip() for t in e_tags.get_text().split(",") if t.strip()]
            param_names = list(dict.fromkeys(re.findall(r"\{\{([a-zA-Z0-9_\-]+)\}\}", tpl)))
            params = [
                {"name": p, "description": p, "required": True}
                for p in param_names
            ]
            payload: dict[str, Any] = {
                "name": name,
                "description": e_desc.get_text().strip(),
                "risk_level": risk,
                "command_template": tpl,
                "params": params,
                "target_tags": tags,
            }
            method = "cmd.update" if existing else "cmd.add"
            if existing:
                payload["query"] = existing["id"]
            self._client.call_async(
                method,
                payload,
                on_success=lambda _r: (
                    self._on_toast(f"Saved atomic command '{name}'"),
                    win.close(),
                    self._on_refresh_all(),
                ),
                on_error=lambda err: self._on_toast(f"Save failed: {err}"),
            )

        btn_save.connect("clicked", _submit)
        btn_row.append(btn_cancel)
        btn_row.append(btn_save)
        box.append(btn_row)
        win.set_child(box)
        win.present()

    def _open_playbook_dialog(self) -> None:
        win = Gtk.Window(title="New Composed Playbook", modal=True, default_width=460)
        root = self.get_root()
        if isinstance(root, Gtk.Window):
            win.set_transient_for(root)

        box = Gtk.Box(orientation=Gtk.Orientation.VERTICAL, spacing=10)
        box.set_margin_top(16)
        box.set_margin_bottom(16)
        box.set_margin_start(16)
        box.set_margin_end(16)

        e_name = Gtk.Entry(placeholder_text="Playbook name (e.g. daily-check)")
        e_desc = Gtk.Entry(placeholder_text="Description")
        box.append(e_name)
        box.append(e_desc)

        checks: list[tuple[str, Gtk.CheckButton]] = []
        box.append(Gtk.Label(label="Select atomic command steps:", xalign=0.0))
        for c in self._commands:
            cb = Gtk.CheckButton(label=f"{c.get('name')} — {c.get('command_template', '')}")
            box.append(cb)
            checks.append((c.get("id", ""), cb))

        btn_row = Gtk.Box(orientation=Gtk.Orientation.HORIZONTAL, spacing=8)
        btn_row.set_halign(Gtk.Align.END)
        btn_cancel = Gtk.Button(label="Cancel")
        btn_cancel.connect("clicked", lambda _b: win.close())
        btn_save = Gtk.Button(label="Create Playbook")
        btn_save.add_css_class("suggested-action")

        def _submit(_b: Gtk.Button) -> None:
            name = e_name.get_text().strip()
            steps = [cid for cid, cb in checks if cb.get_active() and cid]
            if not name or not steps:
                self._on_toast("Enter a playbook name and select at least one step")
                return
            self._client.call_async(
                "cmd.playbook_add",
                {
                    "name": name,
                    "description": e_desc.get_text().strip(),
                    "steps": steps,
                    "target_tags": [],
                },
                on_success=lambda _r: (
                    self._on_toast(f"Created playbook '{name}'"),
                    win.close(),
                    self._on_refresh_all(),
                ),
                on_error=lambda err: self._on_toast(f"Create failed: {err}"),
            )

        btn_save.connect("clicked", _submit)
        btn_row.append(btn_cancel)
        btn_row.append(btn_save)
        box.append(btn_row)
        win.set_child(box)
        win.present()

    def _run_command_or_prompt(self, cmd: dict[str, Any]) -> None:
        params_spec = cmd.get("params") or []
        if not params_spec:
            self._run_atomic(cmd.get("name", ""), {})
            return

        win = Gtk.Window(title=f"Run '{cmd.get('name')}'", modal=True, default_width=400)
        root = self.get_root()
        if isinstance(root, Gtk.Window):
            win.set_transient_for(root)

        box = Gtk.Box(orientation=Gtk.Orientation.VERTICAL, spacing=10)
        box.set_margin_top(16)
        box.set_margin_bottom(16)
        box.set_margin_start(16)
        box.set_margin_end(16)

        entries: list[tuple[str, Gtk.Entry]] = []
        for spec in params_spec:
            pname = spec.get("name", "arg")
            entry = Gtk.Entry(placeholder_text=spec.get("default_value") or pname)
            if spec.get("default_value"):
                entry.set_text(str(spec["default_value"]))
            box.append(Gtk.Label(label=f"{{{{{pname}}}}}", xalign=0.0))
            box.append(entry)
            entries.append((pname, entry))

        btn_row = Gtk.Box(orientation=Gtk.Orientation.HORIZONTAL, spacing=8)
        btn_row.set_halign(Gtk.Align.END)
        btn_cancel = Gtk.Button(label="Cancel")
        btn_cancel.connect("clicked", lambda _b: win.close())
        btn_go = Gtk.Button(label="Run")
        btn_go.add_css_class("suggested-action")
        btn_go.connect(
            "clicked",
            lambda _b: (
                win.close(),
                self._run_atomic(
                    cmd.get("name", ""),
                    {k: e.get_text().strip() for k, e in entries if e.get_text().strip()},
                ),
            ),
        )
        btn_row.append(btn_cancel)
        btn_row.append(btn_go)
        box.append(btn_row)
        win.set_child(box)
        win.present()

    def _run_atomic(self, name: str, params: dict[str, str]) -> None:
        if not self._host:
            return
        self._on_toast(f"Running '{name}' on {self._host.get('name')}…")
        self._client.call_async(
            "ai.run_atomic",
            {"host": self._host["id"], "command": name, "params": params, "source": "linux-gtk4"},
            on_success=lambda res: self._on_toast(
                f"{name}: {res.get('summary') or res.get('reason') or res.get('status')}"
            ),
            on_error=lambda err: self._on_toast(f"Run failed: {err}"),
            timeout=30.0,
        )

    def _remove_command(self, query: str) -> None:
        self._client.call_async(
            "cmd.remove",
            {"query": query},
            on_success=lambda _r: (self._on_toast("Removed atomic command"), self._on_refresh_all()),
            on_error=lambda err: self._on_toast(f"Remove failed: {err}"),
        )

    def _remove_playbook(self, query: str) -> None:
        self._client.call_async(
            "cmd.playbook_remove",
            {"query": query},
            on_success=lambda _r: (self._on_toast("Removed playbook"), self._on_refresh_all()),
            on_error=lambda err: self._on_toast(f"Remove failed: {err}"),
        )

    def _add_policy(self) -> None:
        pat = self._pol_pattern.get_text().strip()
        if not pat:
            return
        idx = self._pol_risk.get_selected()
        risk = RISK_LEVELS[idx][0] if idx < len(RISK_LEVELS) else "high_risk"
        reason = self._pol_reason.get_text().strip() or None
        self._client.call_async(
            "cmd.policy_add",
            {"pattern": pat, "risk_level": risk, "reason": reason},
            on_success=lambda _r: (self._on_toast(f"Added policy rule '{pat}'"), self._on_refresh_all()),
            on_error=lambda err: self._on_toast(f"Add rule failed: {err}"),
        )

    def _remove_policy(self, rule_id: str) -> None:
        self._client.call_async(
            "cmd.policy_remove",
            {"id": rule_id},
            on_success=lambda _r: (self._on_toast("Removed policy rule"), self._on_refresh_all()),
            on_error=lambda err: self._on_toast(f"Remove rule failed: {err}"),
        )
