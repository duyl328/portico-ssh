#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "$0")" && pwd)"
ROOT_DIR="$(cd "$SCRIPT_DIR/../.." && pwd)"
PREFIX="${PORTICO_PREFIX:-$HOME/.local}"
BIN_DIR="$PREFIX/bin"
SHARE_DIR="$PREFIX/share"
LIB_DIR="$SHARE_DIR/portico-linux"

echo "==> [1/3] Building Portico Rust binaries (porticod + portico)..."
(cd "$ROOT_DIR" && cargo build --release -p portico-daemon -p portico-cli)

echo "==> [2/3] Installing binaries and GTK4 app into ${PREFIX}..."
mkdir -p "$BIN_DIR" "$LIB_DIR" "$SHARE_DIR/applications" "$SHARE_DIR/icons/hicolor/scalable/apps"

cp "$ROOT_DIR/target/release/porticod" "$BIN_DIR/porticod"
cp "$ROOT_DIR/target/release/portico" "$BIN_DIR/portico"
ln -sf "portico" "$BIN_DIR/pssh"
rm -rf "$LIB_DIR/portico_linux"
cp -R "$SCRIPT_DIR/portico_linux" "$LIB_DIR/portico_linux"
cp "$SCRIPT_DIR/portico-linux" "$LIB_DIR/portico-linux"
chmod +x "$LIB_DIR/portico-linux" "$BIN_DIR/porticod" "$BIN_DIR/portico"

cat > "$BIN_DIR/portico-linux" << EOF
#!/usr/bin/env bash
exec python3 "$LIB_DIR/portico-linux" "\$@"
EOF
chmod +x "$BIN_DIR/portico-linux"

echo "==> [3/3] Installing Freedesktop .desktop entry and icon..."
cp "$SCRIPT_DIR/data/io.portico.Portico.desktop" "$SHARE_DIR/applications/io.portico.Portico.desktop"
cp "$SCRIPT_DIR/data/io.portico.Portico.svg" "$SHARE_DIR/icons/hicolor/scalable/apps/io.portico.Portico.svg"
command -v gtk-update-icon-cache >/dev/null 2>&1 && gtk-update-icon-cache -f -t "$SHARE_DIR/icons/hicolor" >/dev/null 2>&1 || true
command -v update-desktop-database >/dev/null 2>&1 && update-desktop-database "$SHARE_DIR/applications" || true

echo "==> Done! Launch with: $BIN_DIR/portico-linux"
echo "    (Ensure $BIN_DIR is in your PATH)"
