#!/usr/bin/env bash
set -euo pipefail

ROOT_DIR="$(cd "$(dirname "$0")/.." && pwd)"

echo "==> [1/4] Running Rust workspace unit + real-shell + UDS-agent E2E tests..."
(cd "$ROOT_DIR" && cargo test --workspace)

echo "==> [2/4] Running Linux GTK4 app unit & IPC tests..."
python3 -m unittest discover -s "$ROOT_DIR/apps/linux/tests" -v

echo "==> [3/4] Running real porticod + portico CLI + MCP stdio E2E self-test..."
(cd "$ROOT_DIR" && cargo build -p portico-daemon -p portico-cli >/dev/null)
python3 "$ROOT_DIR/apps/linux/scripts/e2e_self_test.py"

if [[ "$(uname -s)" == "Darwin" ]]; then
  echo "==> [4/4] Running macOS SwiftUI state, page, & live daemon IPC tests..."
  (
    cd "$ROOT_DIR/apps/macos" \
      && PORTICO_REQUIRE_LIVE_DAEMON=1 \
      PORTICOD_BIN="$ROOT_DIR/target/debug/porticod" \
      swift test
  )
fi

echo "==> All verification checks passed."
