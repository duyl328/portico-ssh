"""AI Activity, Safety Approvals (L2/L3), and Telemetry Stats view."""

from __future__ import annotations

from typing import Any, Callable

import gi

gi.require_version("Gtk", "4.0")
gi.require_version("Adw", "1")
from gi.repository import Adw, Gtk  # type: ignore[import-untyped]

from portico_linux.daemon import DaemonClient
from portico_linux.models import (
    collect_session_summaries,
    event_session_key,
    format_agent_badge,
    group_activity_events,
)
from portico_linux.telemetry import export_diagnostic_bundle
from portico_linux.views.commands_policy_view import CommandsPolicySection

APPROVAL_MODES = [
    ("guard_high_risk", "Guard High Risk", "Auto-allow L1/L2; prompt on destructive L3 & sudo"),
    ("delegate_to_agent", "Delegate to Agent", "Trust host AI agent; still log every call"),
    ("strict", "Strict Gate", "Require manual confirmation for both L2 mutations and L3 high-risk"),
]


class AiCenterView(Gtk.ScrolledWindow):
    """Unified control center for AI approvals, approval policy, live calls, and token savings."""

    def __init__(
        self,
        client: DaemonClient,
        on_toast: Callable[[str], None],
        on_approvals_changed: Callable[[int], None],
    ) -> None:
        super().__init__()
        self.set_vexpand(True)
        self._client = client
        self._on_toast = on_toast
        self._on_approvals_changed = on_approvals_changed
        self._approvals: list[dict[str, Any]] = []
        self._activity: dict[str, Any] = {}
        self._selected_session_key: str | None = None
        self._group_by_session: bool = True
        self._commands: list[dict[str, Any]] = []
        self._playbooks: list[dict[str, Any]] = []
        self._policies: list[dict[str, Any]] = []
        self._telemetry: dict[str, Any] = {}
        self._host: dict[str, Any] | None = None
        self._mode: str = "guard_high_risk"
        self._commands_section = CommandsPolicySection(
            client=client,
            on_toast=on_toast,
            on_refresh_all=self.refresh,
        )

        clamp = Adw.Clamp(maximum_size=940)
        clamp.set_margin_top(14)
        clamp.set_margin_bottom(24)
        clamp.set_margin_start(16)
        clamp.set_margin_end(16)

        self._root = Gtk.Box(orientation=Gtk.Orientation.VERTICAL, spacing=16)
        clamp.set_child(self._root)
        self.set_child(clamp)
        self._rebuild()

    def set_host(self, host: dict[str, Any] | None) -> None:
        self._host = host
        self._commands_section.set_host(host)

    def refresh(self) -> None:
        self._client.call_async(
            "approval.list",
            {"only_pending": True},
            on_success=self._on_approvals,
            on_error=lambda _e: None,
        )
        self._client.call_async(
            "config.ai_approval.get",
            {},
            on_success=self._on_mode,
            on_error=lambda _e: None,
        )
        self._client.call_async(
            "ai.activity",
            {"limit": 30},
            on_success=self._on_activity,
            on_error=lambda _e: None,
        )
        self._client.call_async(
            "cmd.list",
            {},
            on_success=self._on_commands,
            on_error=lambda _e: None,
        )
        self._client.call_async(
            "cmd.playbook_list",
            {},
            on_success=self._on_playbooks,
            on_error=lambda _e: None,
        )
        self._client.call_async(
            "cmd.policy_list",
            {},
            on_success=self._on_policies,
            on_error=lambda _e: None,
        )
        self._client.call_async(
            "telemetry.stats",
            {"days": 7},
            on_success=self._on_telemetry,
            on_error=lambda _e: None,
        )

    def _on_commands(self, items: list[dict[str, Any]]) -> None:
        self._commands = items or []
        self._rebuild()

    def _on_playbooks(self, items: list[dict[str, Any]]) -> None:
        self._playbooks = items or []
        self._rebuild()

    def _on_policies(self, items: list[dict[str, Any]]) -> None:
        self._policies = items or []
        self._rebuild()

    def _on_telemetry(self, stats: dict[str, Any]) -> None:
        self._telemetry = stats or {}
        self._rebuild()

    def _on_approvals(self, items: list[dict[str, Any]]) -> None:
        self._approvals = items or []
        self._on_approvals_changed(len(self._approvals))
        self._rebuild()

    def _on_mode(self, cfg: dict[str, Any]) -> None:
        self._mode = (cfg or {}).get("mode", "guard_high_risk")
        self._rebuild()

    def _on_activity(self, snap: dict[str, Any]) -> None:
        self._activity = snap or {}
        self._rebuild()

    def _clear(self) -> None:
        while True:
            child = self._root.get_first_child()
            if child is None:
                break
            self._root.remove(child)

    def _rebuild(self) -> None:
        self._clear()

        # Pending approvals
        appr_group = Adw.PreferencesGroup(
            title=f"Pending AI Approvals ({len(self._approvals)})",
            description="Review high-risk or controlled commands before porticod executes them.",
        )
        btn_refresh = Gtk.Button(icon_name="view-refresh-symbolic")
        btn_refresh.add_css_class("flat")
        btn_refresh.connect("clicked", lambda _b: self.refresh())
        appr_group.set_header_suffix(btn_refresh)

        if not self._approvals:
            appr_group.add(
                Adw.ActionRow(
                    title="No pending approvals",
                    subtitle="Connected AI agents are operating within safe policy boundaries.",
                )
            )
        else:
            for rec in self._approvals:
                rid = rec.get("id", "")
                risk = str(rec.get("risk", "high_risk")).upper()
                host_name = rec.get("host_name", "host")
                cmd = rec.get("command", "")
                reason = rec.get("reason", "")
                row = Adw.ActionRow(
                    title=f"[{risk}] {host_name}: {cmd}",
                    subtitle=reason,
                )
                btn_handover = Gtk.Button(label="Handover")
                btn_handover.set_tooltip_text(
                    "Open interactive SSH terminal to run sudo/password directly (never exposed to AI)"
                )
                btn_handover.set_valign(Gtk.Align.CENTER)
                btn_handover.connect("clicked", lambda _b, x=rid: self._handover(x))
                row.add_suffix(btn_handover)

                btn_approve = Gtk.Button(label="Approve")
                btn_approve.add_css_class("suggested-action")
                btn_approve.set_valign(Gtk.Align.CENTER)
                btn_approve.connect("clicked", lambda _b, x=rid: self._decide(x, True))
                row.add_suffix(btn_approve)

                btn_reject = Gtk.Button(label="Reject")
                btn_reject.add_css_class("destructive-action")
                btn_reject.add_css_class("flat")
                btn_reject.set_valign(Gtk.Align.CENTER)
                btn_reject.connect("clicked", lambda _b, x=rid: self._decide(x, False))
                row.add_suffix(btn_reject)
                appr_group.add(row)
        self._root.append(appr_group)

        # Approval mode selector
        mode_group = Adw.PreferencesGroup(title="AI Safety Gate Mode")
        combo = Adw.ComboRow(title="Approval Policy")
        labels = Gtk.StringList.new([m[1] for m in APPROVAL_MODES])
        combo.set_model(labels)
        cur_idx = next((i for i, m in enumerate(APPROVAL_MODES) if m[0] == self._mode), 0)
        combo.set_selected(cur_idx)
        combo.set_subtitle(APPROVAL_MODES[cur_idx][2])
        combo.connect("notify::selected", self._on_mode_selected)
        mode_group.add(combo)
        self._root.append(mode_group)

        # Telemetry, Token Savings & 1-Click Diagnostic Export card
        if self._telemetry:
            tel_group = Adw.PreferencesGroup(title="Local Telemetry & Diagnostics (7d)")
            agg = self._telemetry.get("aggregate") or {}
            ai_stats = agg.get("ai") or {}
            pool_stats = self._telemetry.get("live_pool") or agg.get("ssh_pool") or {}
            ssh_reuse = pool_stats.get("hit_rate_pct", self._telemetry.get("ssh_pool_reuse_pct"))
            raw_b = int(ai_stats.get("raw_bytes") or self._telemetry.get("ai_raw_bytes") or 0)
            cmp_b = int(
                ai_stats.get("compacted_bytes") or self._telemetry.get("ai_compacted_bytes") or 0
            )
            saved_pct = ((raw_b - cmp_b) * 100.0 / raw_b) if raw_b > 0 else 0.0
            rpc_total = int(agg.get("total_rpc_calls") or self._telemetry.get("total_rpcs") or 0)
            rpc_errs = int(agg.get("total_rpc_errors") or 0)
            tel_row = Adw.ActionRow(
                title=f"AI Compaction Saved {saved_pct:.0f}% Output Bytes",
                subtitle=(
                    f"{rpc_total} RPCs ({rpc_errs} errors) · SSH pool reuse: {ssh_reuse:.0f}%"
                    if ssh_reuse is not None
                    else f"{rpc_total} RPCs ({rpc_errs} errors)"
                ),
            )
            btn_diag = Gtk.Button(label="Export Diag")
            btn_diag.set_valign(Gtk.Align.CENTER)
            btn_diag.connect("clicked", lambda _b: self._export_diag())
            tel_row.add_suffix(btn_diag)
            tel_group.add(tel_row)
            self._root.append(tel_group)

        # Atomic Commands, Playbooks & Custom Policy Rules CRUD section
        self._commands_section.update_data(self._commands, self._playbooks, self._policies)
        if self._commands_section.get_parent() is not None:
            self._commands_section.unparent()
        self._root.append(self._commands_section)

        # Recent audited AI calls with Agent / Session attribution & filtering
        events = self._activity.get("recent_events") or self._activity.get("events") or []
        sessions = self._activity.get("active_sessions") or self._activity.get("sessions") or []
        act_group = Adw.PreferencesGroup(
            title=f"Recent AI Activity ({len(events)})",
            description=f"{len(sessions)} active AI session(s) connected to porticod.",
        )

        # Agent/session filter & grouping bar
        session_summaries = collect_session_summaries(sessions, events)
        if session_summaries:
            filter_box = Gtk.Box(orientation=Gtk.Orientation.HORIZONTAL, spacing=6)
            filter_box.set_margin_bottom(8)
            btn_all = Gtk.Button(label=f"All ({len(events)})")
            btn_all.add_css_class(
                "suggested-action" if self._selected_session_key is None else "flat"
            )
            btn_all.connect("clicked", lambda _b: self._select_session_filter(None))
            filter_box.append(btn_all)

            for summ in session_summaries[:6]:
                key = summ["key"]
                prefix = "● " if summ["online"] else ""
                btn = Gtk.Button(label=f"{prefix}{summ['label']} ({summ['count']})")
                btn.add_css_class(
                    "suggested-action" if self._selected_session_key == key else "flat"
                )
                btn.connect("clicked", lambda _b, k=key: self._select_session_filter(k))
                filter_box.append(btn)

            btn_mode = Gtk.Button(
                label="Grouped" if self._group_by_session else "Timeline"
            )
            btn_mode.add_css_class("flat")
            btn_mode.connect("clicked", lambda _b: self._toggle_group_mode())
            filter_box.append(btn_mode)
            act_group.add(filter_box)

        filtered_events = [
            ev
            for ev in events
            if self._selected_session_key is None
            or event_session_key(ev) == self._selected_session_key
        ]

        if not filtered_events:
            act_group.add(
                Adw.ActionRow(
                    title="No recent AI calls recorded",
                    subtitle="Calls via `portico` CLI and `portico mcp` appear here grouped by Agent & session.",
                )
            )
        elif self._group_by_session:
            for key, items in group_activity_events(filtered_events[:35]):
                first = items[0]
                badge = format_agent_badge(first)
                header_row = Adw.ActionRow(
                    title=f"{badge} ({len(items)} calls)",
                    subtitle=f"Session {first.get('session_id') or key}",
                )
                act_group.add(header_row)
                for ev in items[:10]:
                    act_group.add(self._build_activity_row(ev, include_agent=False))
        else:
            for ev in filtered_events[:25]:
                act_group.add(self._build_activity_row(ev, include_agent=True))
        self._root.append(act_group)

    def _build_activity_row(
        self, ev: dict[str, Any], *, include_agent: bool
    ) -> Adw.ActionRow:
        action = ev.get("action") or ev.get("method") or ev.get("tool") or "rpc"
        host = ev.get("host") or ev.get("host_name") or "fleet"
        cmd = (ev.get("command") or "").strip()
        task = (ev.get("task") or "").strip()
        dur = ev.get("duration_ms")
        status = ev.get("status") or ("ok" if not ev.get("error") else "error")
        badge = format_agent_badge(ev)
        prefix = f"[{badge}] " if include_agent else ""
        title = f"{prefix}{action} -> {host}"
        if cmd:
            title += f": {cmd[:72]}"
        parts = [str(status)]
        if dur is not None:
            parts.append(f"{dur}ms")
        if task:
            parts.append(f"Task: {task}")
        summary = ev.get("result_summary") or ev.get("summary")
        if summary:
            parts.append(str(summary))
        row = Adw.ActionRow(title=title, subtitle=" · ".join(parts))
        pill = Gtk.Label(label=str(status))
        pill.add_css_class("portico-pill")
        pill.add_css_class("portico-pill-ok" if status == "ok" else "portico-pill-warn")
        pill.set_valign(Gtk.Align.CENTER)
        row.add_suffix(pill)
        return row

    def _select_session_filter(self, key: str | None) -> None:
        self._selected_session_key = None if self._selected_session_key == key else key
        self._rebuild()

    def _toggle_group_mode(self) -> None:
        self._group_by_session = not self._group_by_session
        self._rebuild()

    def _run_atomic(self, cmd_name: str) -> None:
        if not self._host:
            return
        self._on_toast(f"Running atomic '{cmd_name}' on {self._host.get('name')}…")
        self._client.call_async(
            "ai.run_atomic",
            {"host": self._host["id"], "command": cmd_name, "params": {}, "source": "linux-gtk4"},
            on_success=lambda res: self._on_toast(
                f"{cmd_name}: {res.get('summary') or res.get('status')}"
            ),
            on_error=lambda err: self._on_toast(f"Run failed: {err}"),
            timeout=30.0,
        )

    def _handover(self, approval_id: str) -> None:
        self._client.call_async(
            "approval.handover",
            {"id": approval_id},
            on_success=lambda res: (
                self._on_toast(
                    f"Handed over to {res.get('terminal_used', 'terminal')} on {res.get('host_name', 'host')}"
                ),
                self.refresh(),
            ),
            on_error=lambda err: self._on_toast(f"Handover failed: {err}"),
            timeout=15.0,
        )

    def _export_diag(self) -> None:
        export_diagnostic_bundle(
            self._client,
            on_success=lambda res: self._on_toast(
                f"Exported diag ({res.get('recent_errors_included', 0)} errors) -> {res.get('output_path', '')}"
            ),
            on_error=lambda err: self._on_toast(f"Diag export failed: {err}"),
        )

    def _decide(self, approval_id: str, approve: bool) -> None:
        self._client.call_async(
            "approval.decide",
            {"id": approval_id, "approve": approve},
            on_success=lambda _r: (
                self._on_toast("Approved AI request" if approve else "Rejected AI request"),
                self.refresh(),
            ),
            on_error=lambda err: self._on_toast(f"Decision failed: {err}"),
        )

    def _on_mode_selected(self, row: Adw.ComboRow, _pspec: Any) -> None:
        idx = row.get_selected()
        if idx >= len(APPROVAL_MODES):
            return
        new_mode = APPROVAL_MODES[idx][0]
        if new_mode == self._mode:
            return
        self._mode = new_mode
        self._client.call_async(
            "config.ai_approval.set",
            {"mode": new_mode},
            on_success=lambda _r: (
                self._on_toast(f"AI policy set to {APPROVAL_MODES[idx][1]}"),
                self.refresh(),
            ),
            on_error=lambda err: self._on_toast(f"Failed to update policy: {err}"),
        )
