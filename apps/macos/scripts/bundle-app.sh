#!/usr/bin/env bash
set -euo pipefail

ROOT_DIR="$(cd "$(dirname "$0")/../../.." && pwd)"
APP_NAME="Portico"
BUNDLE_DIR="$ROOT_DIR/dist/${APP_NAME}.app"

echo "==> Building Rust workspace (porticod + portico)..."
(cd "$ROOT_DIR" && cargo build --release --workspace)

echo "==> Building static Linux SFTP helpers (aarch64 + x86_64)..."
RUST_LLD="$(find "$(rustc --print sysroot)" -name rust-lld 2>/dev/null | head -n 1 || true)"
mkdir -p "$ROOT_DIR/dist/helpers"
if [ -n "$RUST_LLD" ]; then
    for target_pair in "aarch64-unknown-linux-musl:aarch64" "x86_64-unknown-linux-musl:x86_64"; do
        target="${target_pair%%:*}"
        arch="${target_pair##*:}"
        if rustup target list --installed | grep -qx "$target"; then
            (cd "$ROOT_DIR" && RUSTFLAGS="-C linker=$RUST_LLD -C linker-flavor=ld.lld -C target-feature=+crt-static -C opt-level=z -C strip=symbols -C panic=abort" \
                cargo build --release -p portico-sftp-helper --target "$target")
            cp "$ROOT_DIR/target/$target/release/portico-sftp-helper" "$ROOT_DIR/dist/helpers/portico-sftp-helper-linux-$arch"
        fi
    done
fi

echo "==> Building native macOS SwiftUI app..."
(cd "$ROOT_DIR/apps/macos" && swift build -c release)

echo "==> Assembling ${BUNDLE_DIR}..."
# Stop any previously running bundled daemon before replacing & re-signing binaries,
# preventing macOS Local Network privacy from blocking an orphaned stale-signature process.
pkill -f "${BUNDLE_DIR}/Contents/MacOS/porticod" 2>/dev/null || true
rm -rf "$BUNDLE_DIR"
mkdir -p "$BUNDLE_DIR/Contents/MacOS" "$BUNDLE_DIR/Contents/Resources/helpers"

cp "$ROOT_DIR/apps/macos/.build/release/PorticoApp" "$BUNDLE_DIR/Contents/MacOS/PorticoApp"
cp "$ROOT_DIR/target/release/porticod" "$BUNDLE_DIR/Contents/MacOS/porticod"
cp "$ROOT_DIR/target/release/portico" "$BUNDLE_DIR/Contents/MacOS/portico"
ln -sf "portico" "$BUNDLE_DIR/Contents/MacOS/pssh"
if [ -f "$ROOT_DIR/apps/macos/Resources/AppIcon.icns" ]; then
    cp "$ROOT_DIR/apps/macos/Resources/AppIcon.icns" "$BUNDLE_DIR/Contents/Resources/AppIcon.icns"
fi
if [ -d "$ROOT_DIR/dist/helpers" ]; then
    cp "$ROOT_DIR/dist/helpers"/portico-sftp-helper-* "$BUNDLE_DIR/Contents/Resources/helpers/" 2>/dev/null || true
fi

APP_VERSION="${PORTICO_VERSION:-0.1.0}"
APP_VERSION="${APP_VERSION#v}"
cat > "$BUNDLE_DIR/Contents/Info.plist" << EOF
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
    <key>CFBundleDevelopmentRegion</key>
    <string>en</string>
    <key>CFBundleExecutable</key>
    <string>PorticoApp</string>
    <key>CFBundleIconFile</key>
    <string>AppIcon</string>
    <key>CFBundleIdentifier</key>
    <string>io.portico.macos</string>
    <key>CFBundleInfoDictionaryVersion</key>
    <string>6.0</string>
    <key>CFBundleName</key>
    <string>Portico</string>
    <key>CFBundlePackageType</key>
    <string>APPL</string>
    <key>CFBundleShortVersionString</key>
    <string>${APP_VERSION}</string>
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

SIGN_FLAGS=(--force --sign "$SIGN_ID")
if [ "${PORTICO_HARDENED_RUNTIME:-0}" = "1" ] && [ "$SIGN_ID" != "-" ]; then
    SIGN_FLAGS+=(--options runtime --timestamp)
fi

echo "==> Code-signing bundle with identity: ${SIGN_ID}..."
codesign "${SIGN_FLAGS[@]}" "$BUNDLE_DIR/Contents/MacOS/porticod"
codesign "${SIGN_FLAGS[@]}" "$BUNDLE_DIR/Contents/MacOS/portico"
codesign "${SIGN_FLAGS[@]}" --identifier "io.portico.macos" "$BUNDLE_DIR"

echo "==> Ready: $BUNDLE_DIR"
echo "    Launch with: open \"$BUNDLE_DIR\""
