#!/usr/bin/env bash
set -euo pipefail

# Headless background UI verification for Portico.app using Peekaboo.
# Never steals window focus or moves the user's pointer.
# Writes screenshots and AX snapshots strictly to $TMPDIR (never inside the repo).

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"

# Optional --all-pages flag delegates to the multi-page QA runner while keeping
# single-window capture behavior 100% backward compatible by default.
if [[ "${1:-}" == "--all-pages" ]]; then
  shift
  exec "$SCRIPT_DIR/ui-qa-all-pages.sh" "$@"
fi

OUT_DIR="${TMPDIR%/}/portico-ui-qa"
mkdir -p "$OUT_DIR"

REPO_ROOT="$(cd "$SCRIPT_DIR/../../.." && pwd)"
APP_BIN="$REPO_ROOT/dist/Portico.app/Contents/MacOS/PorticoApp"

if ! command -v peekaboo >/dev/null 2>&1; then
  echo "ERROR: peekaboo CLI not found. Install peekaboo to run macOS UI QA." >&2
  exit 1
fi

APP_PID="$(pgrep -f "$APP_BIN" | head -n 1 || true)"
if [[ -n "$APP_PID" ]]; then
  APP_SPEC="PID:$APP_PID"
else
  APP_SPEC="Portico"
fi

WIN_JSON=$(peekaboo window list --app "$APP_SPEC" --json)
WIN_ID=$(python3 -c '
import json, sys
data = json.loads(sys.stdin.read())
windows = data.get("data", {}).get("windows", [])
if not windows:
    sys.exit(1)
# Prefer the largest standard window
windows.sort(key=lambda w: w.get("bounds", {}).get("width", 0) * w.get("bounds", {}).get("height", 0), reverse=True)
print(windows[0]["window_id"])
' <<< "$WIN_JSON") || {
  echo "ERROR: No running Portico window found for $APP_SPEC." >&2
  exit 1
}

RAW_PNG="$OUT_DIR/portico_capture.png"
ANN_PNG="$OUT_DIR/portico_capture_annotated.png"
SEE_JSON="$OUT_DIR/portico_see.json"

peekaboo see --app "$APP_SPEC" --window-id "$WIN_ID" --depth 25 --annotate --path "$RAW_PNG" --json > "$SEE_JSON"

python3 - "$SEE_JSON" "$RAW_PNG" "$ANN_PNG" <<'PY'
import json, sys
see_path, raw_png, ann_png = sys.argv[1:4]
with open(see_path, "r", encoding="utf-8") as f:
    payload = json.load(f)

data = payload.get("data", {})
elements = data.get("ui_elements", [])
summary = {
    "snapshot_id": data.get("snapshot_id"),
    "element_count": len(elements),
    "raw_screenshot": raw_png,
    "annotated_screenshot": ann_png,
    "sample_controls": [
        {
            "id": e.get("id"),
            "role": e.get("role"),
            "label": e.get("label") or e.get("title") or e.get("description"),
            "frame": e.get("frame"),
        }
        for e in elements[:30]
    ],
}
print(json.dumps(summary, ensure_ascii=False, indent=2))
if len(elements) < 5:
    sys.stderr.write("ERROR: Too few accessible UI elements captured.\n")
    sys.exit(2)
PY
