#!/usr/bin/env bash
set -euo pipefail

# Headless, non-focus-stealing Peekaboo multi-page UI QA runner for Portico.app.
# Never passes --foreground, window focus, --space-switch, or --bring-to-current-space.
# Writes all screenshots, AX snapshots, and report.json strictly under ${TMPDIR%/}/portico-ui-qa.

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "$SCRIPT_DIR/../../.." && pwd)"
VIEWS_DIR="$REPO_ROOT/apps/macos/Sources/PorticoApp/Views"
APP_BIN="$REPO_ROOT/dist/Portico.app/Contents/MacOS/PorticoApp"

OUT_DIR="${TMPDIR%/}/portico-ui-qa"
DRY_RUN=0
LAUNCH_ISOLATED=0
APP_SPEC_OVERRIDE=""
SETTLE_SECS="0.55"

usage() {
  cat <<'EOF'
Usage: ui-qa-all-pages.sh [options]

Options:
  --dry-run             Validate bash syntax, dependencies, and accessibilityIdentifier
                        inventory against Views/*.swift without requiring a running GUI.
  --launch-isolated     Start an isolated porticod + Portico.app against a temp
                        /tmp/ptc-uiqa-* PORTICO_DATA_DIR with seeded sample hosts,
                        run full multi-page QA, and clean up automatically on EXIT.
  --app <spec>          Attach to a specific Peekaboo app specifier (e.g. "Portico" or "PID:12345").
  --out-dir <dir>       Override output directory (must stay outside repo; default: $TMPDIR/portico-ui-qa).
  --settle <seconds>    Delay after UI click before capturing snapshot (default: 0.55).
  -h, --help            Show this help message.
EOF
}

while [[ $# -gt 0 ]]; do
  case "$1" in
    --dry-run)
      DRY_RUN=1
      shift
      ;;
    --launch-isolated)
      LAUNCH_ISOLATED=1
      shift
      ;;
    --app)
      [[ $# -ge 2 ]] || { echo "ERROR: --app requires a value" >&2; exit 2; }
      APP_SPEC_OVERRIDE="$2"
      shift 2
      ;;
    --out-dir)
      [[ $# -ge 2 ]] || { echo "ERROR: --out-dir requires a value" >&2; exit 2; }
      OUT_DIR="$2"
      shift 2
      ;;
    --settle)
      [[ $# -ge 2 ]] || { echo "ERROR: --settle requires a value" >&2; exit 2; }
      SETTLE_SECS="$2"
      shift 2
      ;;
    -h|--help)
      usage
      exit 0
      ;;
    *)
      echo "ERROR: Unknown option: $1" >&2
      usage >&2
      exit 2
      ;;
  esac
done

# Guardrail: never write QA artifacts inside the git repository.
case "$OUT_DIR" in
  "$REPO_ROOT"|"$REPO_ROOT"/*)
    echo "ERROR: --out-dir must not reside inside the repository ($REPO_ROOT)." >&2
    exit 2
    ;;
esac

mkdir -p "$OUT_DIR"
REPORT_JSON="$OUT_DIR/report.json"

# ---------------------------------------------------------------------------
# Dry-run mode (CI / headless safe)
# ---------------------------------------------------------------------------
if [[ "$DRY_RUN" -eq 1 ]]; then
  bash -n "$SCRIPT_DIR/ui-qa-peekaboo.sh" "$SCRIPT_DIR/ui-qa-all-pages.sh"

  if ! command -v python3 >/dev/null 2>&1; then
    echo "ERROR: python3 is required." >&2
    exit 1
  fi

  PEEKABOO_PRESENT="false"
  PEEKABOO_VERSION=""
  if command -v peekaboo >/dev/null 2>&1; then
    PEEKABOO_PRESENT="true"
    PEEKABOO_VERSION="$(peekaboo --version 2>/dev/null | head -n 1 || true)"
  fi

  python3 - "$VIEWS_DIR" "$REPORT_JSON" "$PEEKABOO_PRESENT" "$PEEKABOO_VERSION" <<'PY'
import datetime
import json
import os
import re
import sys

views_dir, report_path, peekaboo_present_s, peekaboo_version = sys.argv[1:5]

EXPECTED_INVENTORY = {
    "MainView.swift": [
        "portico-sidebar-toggle",
        "portico-sidebar-search",
        "portico-nav-status",
        "portico-nav-containers",
        "portico-nav-snippets",
        "portico-nav-ai",
        "portico-nav-keys",
        "portico-nav-settings",
        "portico-display-card",
        "portico-display-list",
        "portico-btn-refresh",
        "portico-btn-add-host",
        "portico-btn-new-window",
        "portico-workspace-header",
    ],
    "StatusGridView.swift": [
        "portico-page-status",
        "portico-host-card-",
        "portico-host-row-",
    ],
    "HostDetailView.swift": [
        "portico-page-host-detail",
        "portico-detail-back",
        "portico-detail-tab-overview",
        "portico-detail-tab-files",
        "portico-detail-services-toggle",
    ],
    "ContainersView.swift": [
        "portico-page-containers",
    ],
    "AiCommandsRegistryView.swift": [
        "portico-page-snippets",
    ],
    "AiActivitySheet.swift": [
        "portico-page-ai",
    ],
    "HostsView.swift": [
        "portico-page-keys",
    ],
    "SettingsView.swift": [
        "portico-page-settings",
    ],
    "HostFormSheet.swift": [
        "portico-sheet-host-form",
        "portico-host-form-cancel",
        "portico-host-form-save",
    ],
    "KbiChallengeSheet.swift": [
        "portico-sheet-kbi",
    ],
}

missing = []
found = []
file_checks = []

for filename, anchors in EXPECTED_INVENTORY.items():
    fpath = os.path.join(views_dir, filename)
    if not os.path.isfile(fpath):
        missing.append({"file": filename, "anchor": "*", "reason": "file_not_found"})
        file_checks.append({"file": filename, "ok": False, "expected": len(anchors), "matched": 0})
        continue
    with open(fpath, "r", encoding="utf-8") as f:
        text = f.read()

    matched_here = 0
    for anchor in anchors:
        if f'"{anchor}' in text:
            matched_here += 1
            found.append({"file": filename, "anchor": anchor})
        else:
            missing.append({"file": filename, "anchor": anchor, "reason": "identifier_not_found"})
    file_checks.append({
        "file": filename,
        "ok": matched_here == len(anchors),
        "expected": len(anchors),
        "matched": matched_here,
    })

# Also inventory all .accessibilityIdentifier(...) occurrences across Views/*.swift
all_declared = {}
id_pattern = re.compile(r'\.accessibilityIdentifier\(([^)]+)\)')
for fname in sorted(os.listdir(views_dir)):
    if not fname.endswith(".swift"):
        continue
    with open(os.path.join(views_dir, fname), "r", encoding="utf-8") as f:
        matches = id_pattern.findall(f.read())
    if matches:
        all_declared[fname] = [m.strip() for m in matches]

ok = len(missing) == 0
report = {
    "mode": "dry-run",
    "timestamp": datetime.datetime.now(datetime.timezone.utc).isoformat(),
    "views_dir": views_dir,
    "dependencies": {
        "bash_syntax_ok": True,
        "python3_ok": True,
        "peekaboo_present": peekaboo_present_s == "true",
        "peekaboo_version": peekaboo_version,
    },
    "inventory": {
        "expected_count": sum(len(v) for v in EXPECTED_INVENTORY.values()),
        "matched_count": len(found),
        "missing": missing,
        "files": file_checks,
        "declared_modifiers": all_declared,
    },
    "summary": {
        "total_checks": sum(len(v) for v in EXPECTED_INVENTORY.values()),
        "passed": len(found),
        "failed": len(missing),
        "skipped": 0,
        "ok": ok,
    },
}

with open(report_path, "w", encoding="utf-8") as f:
    json.dump(report, f, ensure_ascii=False, indent=2)

print(json.dumps({
    "mode": "dry-run",
    "ok": ok,
    "matched": len(found),
    "expected": report["inventory"]["expected_count"],
    "missing": missing,
    "peekaboo_present": report["dependencies"]["peekaboo_present"],
    "report_json": report_path,
}, ensure_ascii=False, indent=2))

if not ok:
    sys.exit(1)
PY
  exit 0
fi

# ---------------------------------------------------------------------------
# Live / Isolated GUI QA mode
# ---------------------------------------------------------------------------
if ! command -v peekaboo >/dev/null 2>&1; then
  echo "ERROR: peekaboo CLI not found. Install peekaboo to run macOS UI QA." >&2
  exit 1
fi
if ! command -v python3 >/dev/null 2>&1; then
  echo "ERROR: python3 is required." >&2
  exit 1
fi

ISOLATED_DATA_DIR=""
ISOLATED_DAEMON_PID=""
ISOLATED_APP_PID=""

cleanup_isolated() {
  if [[ -n "$ISOLATED_APP_PID" ]]; then
    kill "$ISOLATED_APP_PID" 2>/dev/null || true
    wait "$ISOLATED_APP_PID" 2>/dev/null || true
  fi
  if [[ -n "$ISOLATED_DAEMON_PID" ]]; then
    kill "$ISOLATED_DAEMON_PID" 2>/dev/null || true
    wait "$ISOLATED_DAEMON_PID" 2>/dev/null || true
  fi
  if [[ -n "$ISOLATED_DATA_DIR" && -d "$ISOLATED_DATA_DIR" ]]; then
    rm -rf "$ISOLATED_DATA_DIR"
  fi
}
trap cleanup_isolated EXIT

locate_porticod() {
  local candidates=(
    "$REPO_ROOT/dist/Portico.app/Contents/MacOS/porticod"
    "$REPO_ROOT/target/release/porticod"
    "$REPO_ROOT/target/debug/porticod"
  )
  for c in "${candidates[@]}"; do
    if [[ -x "$c" ]]; then
      echo "$c"
      return 0
    fi
  done
  return 1
}

if [[ "$LAUNCH_ISOLATED" -eq 1 ]]; then
  if [[ ! -x "$APP_BIN" ]]; then
    echo "==> dist/Portico.app not found; building bundle via bundle-app.sh..." >&2
    "$SCRIPT_DIR/bundle-app.sh" >&2
  fi
  PORTICOD_BIN="$(locate_porticod || true)"
  if [[ -z "$PORTICOD_BIN" ]]; then
    echo "ERROR: porticod binary not found after build." >&2
    exit 1
  fi

  ISOLATED_DATA_DIR="$(mktemp -d /tmp/ptc-uiqa-XXXXXX)"
  ISOLATED_SOCK="$ISOLATED_DATA_DIR/porticod.sock"

  "$PORTICOD_BIN" --data-dir "$ISOLATED_DATA_DIR" --socket "$ISOLATED_SOCK" \
    >"$OUT_DIR/isolated_porticod.log" 2>&1 &
  ISOLATED_DAEMON_PID="$!"

  # Wait for socket readiness and seed sample hosts (probe_policy=off so UI QA stays deterministic & offline-safe)
  python3 - "$ISOLATED_SOCK" <<'PY'
import json
import os
import socket
import sys
import time

sock_path = sys.argv[1]

def rpc(req_id, method, params):
    payload = json.dumps({"id": req_id, "method": method, "params": params}).encode("utf-8") + b"\n"
    with socket.socket(socket.AF_UNIX, socket.SOCK_STREAM) as s:
        s.settimeout(5.0)
        s.connect(sock_path)
        s.sendall(payload)
        chunks = []
        while True:
            chunk = s.recv(65536)
            if not chunk:
                break
            chunks.append(chunk)
            if b"\n" in chunk:
                break
    raw = b"".join(chunks).decode("utf-8").strip()
    return json.loads(raw)

ready = False
for _ in range(60):
    if os.path.exists(sock_path):
        try:
            res = rpc(1, "daemon.status", {})
            if res.get("error") is None:
                ready = True
                break
        except OSError:
            pass
    time.sleep(0.1)

if not ready:
    sys.stderr.write(f"ERROR: Isolated porticod did not become ready at {sock_path}\n")
    sys.exit(1)

seed_hosts = [
    {
        "name": "uiqa-dev-01",
        "group": "QA-Lab",
        "tags": ["uiqa", "linux"],
        "username": "ubuntu",
        "endpoints": [{"label": "LAN", "address": "127.0.0.1", "port": 2222, "priority": 0}],
        "auth": {"type": "agent_or_default"},
        "probe_policy": {"mode": "off"},
        "tier": "dev",
        "profile": {"hardware": "QA Sandbox Node", "purpose": "Automated UI verification"},
    },
    {
        "name": "uiqa-gpu-02",
        "group": "QA-Lab",
        "tags": ["uiqa", "gpu"],
        "username": "root",
        "endpoints": [{"label": "LAN", "address": "127.0.0.1", "port": 2223, "priority": 0}],
        "auth": {"type": "agent_or_default"},
        "probe_policy": {"mode": "off"},
        "tier": "staging",
        "profile": {"hardware": "Jetson Orin NX", "purpose": "Multi-page layout check"},
    },
]

for idx, host in enumerate(seed_hosts, start=2):
    res = rpc(idx, "host.add", host)
    if res.get("error") is not None:
        sys.stderr.write(f"ERROR: Failed to seed host {host['name']}: {res}\n")
        sys.exit(1)
PY

  PORTICO_DATA_DIR="$ISOLATED_DATA_DIR" PORTICOD_BIN="$PORTICOD_BIN" \
    "$APP_BIN" >"$OUT_DIR/isolated_app.log" 2>&1 &
  ISOLATED_APP_PID="$!"
  APP_SPEC="PID:$ISOLATED_APP_PID"

  # Wait up to 15s for the isolated Portico window to appear
  WIN_ID=""
  for _ in $(seq 1 30); do
    WIN_JSON="$(peekaboo window list --app "$APP_SPEC" --json 2>/dev/null || true)"
    if [[ -n "$WIN_JSON" ]]; then
      WIN_ID="$(python3 -c '
import json, sys
try:
    data = json.loads(sys.stdin.read())
except Exception:
    sys.exit(1)
windows = data.get("data", {}).get("windows", [])
if not windows:
    sys.exit(1)
windows.sort(key=lambda w: w.get("bounds", {}).get("width", 0) * w.get("bounds", {}).get("height", 0), reverse=True)
print(windows[0]["window_id"])
' <<< "$WIN_JSON" 2>/dev/null || true)"
    fi
    if [[ -n "$WIN_ID" ]]; then
      break
    fi
    sleep 0.5
  done

  if [[ -z "$WIN_ID" ]]; then
    echo "ERROR: Isolated Portico.app ($APP_SPEC) did not open a window within 15s." >&2
    exit 1
  fi
  sleep 1.0
else
  if [[ -n "$APP_SPEC_OVERRIDE" ]]; then
    APP_SPEC="$APP_SPEC_OVERRIDE"
  else
    APP_PID="$(pgrep -f "$APP_BIN" | head -n 1 || true)"
    if [[ -n "$APP_PID" ]]; then
      APP_SPEC="PID:$APP_PID"
    else
      APP_SPEC="Portico"
    fi
  fi

  WIN_JSON="$(peekaboo window list --app "$APP_SPEC" --json)"
  WIN_ID="$(python3 -c '
import json, sys
data = json.loads(sys.stdin.read())
windows = data.get("data", {}).get("windows", [])
if not windows:
    sys.exit(1)
windows.sort(key=lambda w: w.get("bounds", {}).get("width", 0) * w.get("bounds", {}).get("height", 0), reverse=True)
print(windows[0]["window_id"])
' <<< "$WIN_JSON")" || {
    echo "ERROR: No running Portico window found for $APP_SPEC." >&2
    exit 1
  }
fi

MODE_LABEL="live"
if [[ "$LAUNCH_ISOLATED" -eq 1 ]]; then
  MODE_LABEL="isolated"
fi

# Run full multi-page observation, navigation, toggles, and sheet QA in Python
# using Peekaboo's background-only CLI commands (never --foreground).
python3 - "$APP_SPEC" "$WIN_ID" "$OUT_DIR" "$REPORT_JSON" "$MODE_LABEL" "$SETTLE_SECS" <<'PY'
import datetime
import json
import os
import subprocess
import sys
import time

app_spec, win_id, out_dir, report_path, mode_label, settle_raw = sys.argv[1:7]
settle_secs = float(settle_raw)

PAGES = [
    {"key": "status", "title": "主机", "nav_id": "portico-nav-status", "page_id": "portico-page-status"},
    {"key": "containers", "title": "容器", "nav_id": "portico-nav-containers", "page_id": "portico-page-containers"},
    {"key": "snippets", "title": "命令片段", "nav_id": "portico-nav-snippets", "page_id": "portico-page-snippets"},
    {"key": "ai", "title": "AI 协同", "nav_id": "portico-nav-ai", "page_id": "portico-page-ai"},
    {"key": "keys", "title": "密钥", "nav_id": "portico-nav-keys", "page_id": "portico-page-keys"},
    {"key": "settings", "title": "设置", "nav_id": "portico-nav-settings", "page_id": "portico-page-settings"},
]


def run_cmd(cmd):
    proc = subprocess.run(cmd, capture_output=True, text=True)
    if proc.returncode != 0:
        raise RuntimeError(f"Command failed ({proc.returncode}): {' '.join(cmd)}\n{proc.stderr.strip()}")
    return proc.stdout


def extract_texts(elem):
    vals = []
    for k in ("identifier", "ax_identifier", "label", "title", "description", "help", "value"):
        v = elem.get(k)
        if isinstance(v, str) and v.strip():
            vals.append(v.strip())
    return vals


def write_ax_tree(elements, ax_path):
    lines = []
    for e in elements:
        eid = e.get("id", "")
        role = e.get("role", "")
        ident = e.get("identifier") or e.get("ax_identifier") or ""
        label = e.get("label") or e.get("title") or e.get("description") or e.get("value") or ""
        ident_part = f" id={ident}" if ident else ""
        label_part = f" label={label!r}" if label else ""
        lines.append(f"{eid} [{role}]{ident_part}{label_part}")
    with open(ax_path, "w", encoding="utf-8") as f:
        f.write("\n".join(lines) + "\n")


def capture_step(step_name):
    raw_png = os.path.join(out_dir, f"{step_name}.png")
    ann_png = os.path.join(out_dir, f"{step_name}_annotated.png")
    see_json = os.path.join(out_dir, f"{step_name}_see.json")
    ax_tree = os.path.join(out_dir, f"{step_name}_axtree.txt")

    stdout = run_cmd([
        "peekaboo", "see",
        "--app", app_spec,
        "--window-id", str(win_id),
        "--depth", "25",
        "--fresh",
        "--annotate",
        "--path", raw_png,
        "--json",
    ])
    with open(see_json, "w", encoding="utf-8") as f:
        f.write(stdout)

    payload = json.loads(stdout)
    data = payload.get("data", {})
    elements = data.get("ui_elements", [])
    write_ax_tree(elements, ax_tree)
    return {
        "snapshot_id": data.get("snapshot_id"),
        "elements": elements,
        "raw_png": raw_png,
        "annotated_png": ann_png if os.path.exists(ann_png) else raw_png,
        "see_json": see_json,
        "ax_tree": ax_tree,
    }


def find_element(elements, *, identifiers=(), exact_labels=(), contains_labels=()):
    # 1. Exact accessibility identifier match
    for want in identifiers:
        for e in elements:
            ident = e.get("identifier") or e.get("ax_identifier") or ""
            if ident == want:
                return e
    # 2. Exact label/title/description match
    for want in exact_labels:
        for e in elements:
            for txt in extract_texts(e):
                if txt == want:
                    return e
    # 3. Substring label/help match
    for want in contains_labels:
        for e in elements:
            for txt in extract_texts(e):
                if want in txt:
                    return e
    return None


def click_element(snap_id, elem):
    run_cmd([
        "peekaboo", "click",
        "--on", elem["id"],
        "--window-id", str(win_id),
        "--snapshot", snap_id,
    ])
    time.sleep(settle_secs)


def collect_signals(elements, expected_id, expected_title):
    signals = []
    for e in elements:
        texts = extract_texts(e)
        if expected_id and any(t == expected_id for t in texts):
            signals.append(f"id:{expected_id}")
        if expected_title and any(expected_title in t for t in texts):
            signals.append(f"title:{expected_title}")
    # Preserve order, deduplicate
    return list(dict.fromkeys(signals))


pages_report = []
interactions_report = []

# Initial observation
current = capture_step("00_initial")

# If sidebar is collapsed (nav-status missing), expand it via sidebar toggle
if find_element(current["elements"], identifiers=("portico-nav-status",), exact_labels=("主机",)) is None:
    toggle = find_element(
        current["elements"],
        identifiers=("portico-sidebar-toggle",),
        contains_labels=("展开侧边栏", "收起侧边栏"),
    )
    if toggle is not None:
        click_element(current["snapshot_id"], toggle)
        current = capture_step("00_sidebar_expanded")

# 1. Visit all 6 sidebar pages
for idx, page in enumerate(PAGES, start=1):
    step = f"0{idx}_page_{page['key']}"
    nav_elem = find_element(
        current["elements"],
        identifiers=(page["nav_id"],),
        exact_labels=(page["title"],),
        contains_labels=(page["title"],),
    )
    if nav_elem is None:
        pages_report.append({
            "step": step,
            "page": page["key"],
            "title": page["title"],
            "nav_id": page["nav_id"],
            "expected_page_id": page["page_id"],
            "status": "failed",
            "error": f"Sidebar nav element not found ({page['nav_id']} / {page['title']})",
        })
        continue

    click_element(current["snapshot_id"], nav_elem)
    current = capture_step(step)
    signals = collect_signals(current["elements"], page["page_id"], page["title"])
    elem_count = len(current["elements"])
    passed = elem_count >= 5 and len(signals) > 0
    pages_report.append({
        "step": step,
        "page": page["key"],
        "title": page["title"],
        "nav_id": page["nav_id"],
        "expected_page_id": page["page_id"],
        "element_count": elem_count,
        "matched_signals": signals,
        "raw_screenshot": current["raw_png"],
        "annotated_screenshot": current["annotated_png"],
        "see_json": current["see_json"],
        "ax_tree": current["ax_tree"],
        "status": "passed" if passed else "failed",
        "error": None if passed else f"element_count={elem_count}, matched_signals={signals}",
    })

# 2. Return to Hosts (status) page for Card/List toggle & Add Host sheet flow
nav_status = find_element(
    current["elements"],
    identifiers=("portico-nav-status",),
    exact_labels=("主机",),
)
if nav_status is not None:
    click_element(current["snapshot_id"], nav_status)
    current = capture_step("07_hosts_return")

# 2a. Toggle List -> Card display mode on Hosts
list_btn = find_element(
    current["elements"],
    identifiers=("portico-display-list",),
    contains_labels=("紧凑列表视图",),
)
card_btn = find_element(
    current["elements"],
    identifiers=("portico-display-card",),
    contains_labels=("状态卡片视图",),
)
if list_btn is not None and card_btn is not None:
    click_element(current["snapshot_id"], list_btn)
    list_snap = capture_step("08_hosts_list_mode")
    list_ok = len(list_snap["elements"]) >= 5
    interactions_report.append({
        "step": "toggle_list_mode",
        "status": "passed" if list_ok else "failed",
        "element_count": len(list_snap["elements"]),
        "annotated_screenshot": list_snap["annotated_png"],
        "see_json": list_snap["see_json"],
        "ax_tree": list_snap["ax_tree"],
    })

    card_btn_after = find_element(
        list_snap["elements"],
        identifiers=("portico-display-card",),
        contains_labels=("状态卡片视图",),
    )
    if card_btn_after is not None:
        click_element(list_snap["snapshot_id"], card_btn_after)
        card_snap = capture_step("09_hosts_card_mode")
        card_ok = len(card_snap["elements"]) >= 5
        current = card_snap
        interactions_report.append({
            "step": "toggle_card_mode",
            "status": "passed" if card_ok else "failed",
            "element_count": len(card_snap["elements"]),
            "annotated_screenshot": card_snap["annotated_png"],
            "see_json": card_snap["see_json"],
            "ax_tree": card_snap["ax_tree"],
        })
    else:
        current = list_snap
        interactions_report.append({
            "step": "toggle_card_mode",
            "status": "failed",
            "error": "Card display toggle not found after switching to list mode",
        })
else:
    interactions_report.append({
        "step": "toggle_card_list_mode",
        "status": "skipped",
        "reason": "Display mode toggles hidden (no hosts configured in attached instance)",
    })

# 2b. Open and cancel Add Host sheet
add_btn = find_element(
    current["elements"],
    identifiers=("portico-btn-add-host",),
    contains_labels=("添加主机",),
)
if add_btn is None:
    interactions_report.append({
        "step": "add_host_sheet_open_and_cancel",
        "status": "failed",
        "error": "Add host button (portico-btn-add-host) not found",
    })
else:
    click_element(current["snapshot_id"], add_btn)
    sheet_snap = capture_step("10_sheet_add_host")
    sheet_signals = collect_signals(sheet_snap["elements"], "portico-sheet-host-form", "添加主机")
    cancel_btn = find_element(
        sheet_snap["elements"],
        identifiers=("portico-host-form-cancel",),
        exact_labels=("取消",),
    )
    sheet_opened = len(sheet_snap["elements"]) >= 5 and (len(sheet_signals) > 0 or cancel_btn is not None)
    if cancel_btn is not None:
        click_element(sheet_snap["snapshot_id"], cancel_btn)
        closed_snap = capture_step("11_sheet_add_host_closed")
        still_open = find_element(
            closed_snap["elements"],
            identifiers=("portico-host-form-save",),
        ) is not None
        interactions_report.append({
            "step": "add_host_sheet_open_and_cancel",
            "status": "passed" if (sheet_opened and not still_open) else "failed",
            "element_count": len(sheet_snap["elements"]),
            "matched_signals": sheet_signals,
            "sheet_dismissed": not still_open,
            "annotated_screenshot": sheet_snap["annotated_png"],
            "see_json": sheet_snap["see_json"],
            "ax_tree": sheet_snap["ax_tree"],
        })
    else:
        interactions_report.append({
            "step": "add_host_sheet_open_and_cancel",
            "status": "failed",
            "element_count": len(sheet_snap["elements"]),
            "matched_signals": sheet_signals,
            "error": "Cancel button (portico-host-form-cancel / 取消) not found on Add Host sheet",
            "annotated_screenshot": sheet_snap["annotated_png"],
            "see_json": sheet_snap["see_json"],
            "ax_tree": sheet_snap["ax_tree"],
        })

all_checks = pages_report + interactions_report
passed_count = sum(1 for c in all_checks if c["status"] == "passed")
failed_count = sum(1 for c in all_checks if c["status"] == "failed")
skipped_count = sum(1 for c in all_checks if c["status"] == "skipped")
overall_ok = failed_count == 0 and passed_count >= len(PAGES)

report = {
    "mode": mode_label,
    "timestamp": datetime.datetime.now(datetime.timezone.utc).isoformat(),
    "app_spec": app_spec,
    "window_id": win_id,
    "out_dir": out_dir,
    "pages": pages_report,
    "interactions": interactions_report,
    "summary": {
        "total_checks": len(all_checks),
        "passed": passed_count,
        "failed": failed_count,
        "skipped": skipped_count,
        "ok": overall_ok,
    },
}

with open(report_path, "w", encoding="utf-8") as f:
    json.dump(report, f, ensure_ascii=False, indent=2)

print(json.dumps({
    "mode": mode_label,
    "app_spec": app_spec,
    "window_id": win_id,
    "report_json": report_path,
    "summary": report["summary"],
}, ensure_ascii=False, indent=2))

if not overall_ok:
    sys.exit(1)
PY
