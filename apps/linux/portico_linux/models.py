"""Formatting and domain display helpers shared across Linux GTK4 views."""

from __future__ import annotations

from typing import Any


def format_bytes(num_bytes: int | float | None) -> str:
    if num_bytes is None:
        return "—"
    value = float(max(0.0, num_bytes))
    units = ("B", "KiB", "MiB", "GiB", "TiB")
    idx = 0
    while value >= 1024.0 and idx < len(units) - 1:
        value /= 1024.0
        idx += 1
    if idx == 0:
        return f"{int(value)} B"
    return f"{value:.1f} {units[idx]}"


def format_speed(bps: float | None) -> str:
    if not bps or bps <= 0:
        return "0 B/s"
    return f"{format_bytes(bps)}/s"


def format_uptime(seconds: int | None) -> str:
    if seconds is None or seconds < 0:
        return "—"
    days, rem = divmod(int(seconds), 86400)
    hours, rem = divmod(rem, 3600)
    mins, _ = divmod(rem, 60)
    if days > 0:
        return f"{days}d {hours}h"
    if hours > 0:
        return f"{hours}h {mins}m"
    return f"{mins}m"


def host_display_group(host: dict[str, Any]) -> str:
    raw = (host.get("group") or "").strip()
    if not raw or raw.lower() == "imported":
        return "Hosts"
    return raw


def primary_endpoint_label(host: dict[str, Any]) -> str:
    endpoints = host.get("endpoints") or []
    if not endpoints:
        return "—"
    locked = next((e for e in endpoints if e.get("locked")), None)
    ep = locked or sorted(endpoints, key=lambda e: e.get("priority", 0))[0]
    port = ep.get("port", 22)
    addr = ep.get("address", "")
    return f"{addr}:{port}" if port != 22 else addr


def auth_display_label(auth: dict[str, Any] | None) -> str:
    if not auth:
        return "Auto"
    kind = auth.get("type", "")
    if kind == "vault_secret":
        return "Vault Managed"
    if kind == "external_key_file":
        return "Local Key"
    return "Auto Cascade"


def os_symbolic_icon(os_name: str | None) -> str:
    """Return a standard Freedesktop / Adwaita symbolic icon name."""
    lower = (os_name or "").lower()
    if any(k in lower for k in ("ubuntu", "debian", "fedora", "arch", "linux", "alpine", "jetson")):
        return "computer-symbolic"
    if any(k in lower for k in ("macos", "darwin")):
        return "laptop-symbolic"
    if "windows" in lower:
        return "video-display-symbolic"
    if any(k in lower for k in ("openwrt", "router")):
        return "network-wired-symbolic"
    return "network-server-symbolic"


def rtt_badge_css_class(rtt_ms: int | None) -> str:
    if rtt_ms is None:
        return "dim-label"
    if rtt_ms <= 25:
        return "portico-pill-ok"
    if rtt_ms <= 120:
        return "portico-pill-warn"
    return "portico-pill-danger"


def host_matches_query(host: dict[str, Any], query: str) -> bool:
    needle = query.strip().lower()
    if not needle:
        return True
    haystack_parts = [
        host.get("name") or "",
        host.get("alias") or "",
        host.get("group") or "",
        host.get("username") or "",
        " ".join(host.get("tags") or []),
        (host.get("profile") or {}).get("purpose") or "",
        (host.get("profile") or {}).get("hardware") or "",
    ]
    for ep in host.get("endpoints") or []:
        haystack_parts.append(ep.get("address") or "")
        haystack_parts.append(ep.get("label") or "")
    return needle in " ".join(haystack_parts).lower()


def sort_remote_entries(
    entries: list[dict[str, Any]],
    show_hidden: bool = False,
) -> list[dict[str, Any]]:
    """Sort remote SFTP entries directories-first, case-insensitive, optionally filtering dotfiles."""
    filtered = [
        e for e in entries
        if show_hidden or not (e.get("name") or "").startswith(".")
    ]
    return sorted(
        filtered,
        key=lambda e: (not bool(e.get("is_dir")), (e.get("name") or "").lower()),
    )


def filter_host_services(
    services: list[dict[str, Any]],
    mode: str = "active",
    include_system: bool = False,
    query: str = "",
) -> list[dict[str, Any]]:
    """Filter host services for active/starting/autostart/all views, always surfacing starting/failed."""
    q = query.strip().lower()
    out: list[dict[str, Any]] = []
    for svc in services:
        state = (svc.get("state") or "unknown").lower()
        is_starting_or_failed = state in ("starting", "failed")
        if not include_system and bool(svc.get("is_system")) and not is_starting_or_failed:
            continue
        if mode == "active" and state not in ("starting", "running", "stopping", "failed"):
            continue
        if mode == "starting" and state not in ("starting", "failed", "stopping"):
            continue
        if mode == "autostart" and not bool(svc.get("auto_start")):
            continue
        if q:
            hay = " ".join(
                str(svc.get(k) or "")
                for k in ("name", "description", "manager", "command_or_path")
            ).lower()
            if q not in hay:
                continue
        out.append(svc)
    return out


def service_state_badge(state: str) -> tuple[str, str]:
    """Returns (display_label, css_class) for a normalized HostServiceEntry state."""
    st = (state or "unknown").lower()
    if st == "starting":
        return ("Starting", "portico-pill-warn")
    if st == "running":
        return ("Running", "portico-pill-ok")
    if st == "failed":
        return ("Failed", "portico-pill-danger")
    if st == "stopping":
        return ("Stopping", "portico-pill-warn")
    if st == "exited":
        return ("Exited", "dim-label")
    if st == "stopped":
        return ("Stopped", "dim-label")
    return ("Unknown", "dim-label")
