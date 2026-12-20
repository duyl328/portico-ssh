#!/usr/bin/env bash
set -euo pipefail

ROOT_DIR="$(cd "$(dirname "$0")/../../.." && pwd)"
APP_NAME="Portico"
BUNDLE_DIR="$ROOT_DIR/dist/${APP_NAME}.app"

echo "==> Building Rust workspace (porticod + portico)..."
(cd "$ROOT_DIR" && cargo build --release --workspace)

echo "==> Building native macOS SwiftUI app..."
(cd "$ROOT_DIR/apps/macos" && swift build -c release)

echo "==> Assembling ${BUNDLE_DIR}..."
# Stop any previously running bundled daemon before replacing & re-signing binaries,
# preventing macOS Local Network privacy from blocking an orphaned stale-signature process.
pkill -f "${BUNDLE_DIR}/Contents/MacOS/porticod" 2>/dev/null || true
rm -rf "$BUNDLE_DIR"
mkdir -p "$BUNDLE_DIR/Contents/MacOS" "$BUNDLE_DIR/Contents/Resources"

cp "$ROOT_DIR/apps/macos/.build/release/PorticoApp" "$BUNDLE_DIR/Contents/MacOS/PorticoApp"
cp "$ROOT_DIR/target/release/porticod" "$BUNDLE_DIR/Contents/MacOS/porticod"
cp "$ROOT_DIR/target/release/portico" "$BUNDLE_DIR/Contents/MacOS/portico"

cat > "$BUNDLE_DIR/Contents/Info.plist" << 'EOF'
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
    <key>CFBundleDevelopmentRegion</key>
    <string>en</string>
    <key>CFBundleExecutable</key>
    <string>PorticoApp</string>
    <key>CFBundleIdentifier</key>
    <string>io.portico.macos</string>
    <key>CFBundleInfoDictionaryVersion</key>
    <string>6.0</string>
    <key>CFBundleName</key>
    <string>Portico</string>
    <key>CFBundlePackageType</key>
    <string>APPL</string>
    <key>CFBundleShortVersionString</key>
    <string>0.1.0</string>
    <key>CFBundleVersion</key>
    <string>1</string>
    <key>LSMinimumSystemVersion</key>
    <string>26.0</string>
    <key>NSHighResolutionCapable</key>
    <true/>
    <key>NSLocalNetworkUsageDescription</key>
    <string>Portico 需要访问本地网络以连接和监控你的局域网服务器、路由器与机器人设备。</string>
</dict>
</plist>
EOF

# Bind Info.plist & bundle identifier cleanly so macOS 15+/26+ Local Network Privacy
# prompts reliably and persists authorization across rebuilds when a dev cert is present.
SIGN_ID="${PORTICO_SIGN_IDENTITY:-}"
if [ -z "$SIGN_ID" ]; then
    SIGN_ID="$(security find-identity -v -p codesigning 2>/dev/null | awk '/Apple Development:/{print $2; exit}')"
fi
if [ -z "$SIGN_ID" ]; then
    SIGN_ID="-"
fi

echo "==> Code-signing bundle with identity: ${SIGN_ID}..."
codesign --force --sign "$SIGN_ID" "$BUNDLE_DIR/Contents/MacOS/porticod"
codesign --force --sign "$SIGN_ID" "$BUNDLE_DIR/Contents/MacOS/portico"
codesign --force --sign "$SIGN_ID" --identifier "io.portico.macos" "$BUNDLE_DIR"

echo "==> Ready: $BUNDLE_DIR"
echo "    Launch with: open \"$BUNDLE_DIR\""
