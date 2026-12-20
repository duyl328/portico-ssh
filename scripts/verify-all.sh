#!/usr/bin/env bash
set -euo pipefail

ROOT_DIR="$(cd "$(dirname "$0")/.." && pwd)"

echo "==> [1/2] Running Rust workspace unit + real-shell + UDS-agent E2E tests..."
(cd "$ROOT_DIR" && cargo test --workspace)

if [[ "$(uname -s)" == "Darwin" ]]; then
  echo "==> [2/2] Running macOS SwiftUI state & protocol tests..."
  (cd "$ROOT_DIR/apps/macos" && swift test)
fi

echo "==> All verification checks passed."
