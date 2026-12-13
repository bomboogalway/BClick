#!/usr/bin/env bash
set -euo pipefail

VERSION="${1:-2.5.1}"
SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "$SCRIPT_DIR/../.." && pwd)"
BUILD_DIR="$REPO_ROOT/publish/macos-build"
APP_BUNDLE="$BUILD_DIR/BClick.app"
DMG_STAGE="$BUILD_DIR/dmg-stage"
OUT_DIR="$REPO_ROOT/publish/macos"
DMG_PATH="$OUT_DIR/BClick-v${VERSION}-macOS-Catalina.dmg"

rm -rf "$BUILD_DIR"
mkdir -p "$APP_BUNDLE/Contents/MacOS" "$APP_BUNDLE/Contents/Resources" "$DMG_STAGE" "$OUT_DIR"

echo "=== Compiling native Swift macOS Catalina (10.15+) binary (x86_64) ==="
SDK_PATH="$(xcrun --show-sdk-path --sdk macosx)"
swiftc -O \
  -target x86_64-apple-macos10.15 \
  -sdk "$SDK_PATH" \
  -framework AppKit \
  -framework CoreGraphics \
  -framework ApplicationServices \
  -framework CryptoKit \
  "$SCRIPT_DIR/Sources/CryptoSession.swift" \
  "$SCRIPT_DIR/Sources/Protocol.swift" \
  "$SCRIPT_DIR/Sources/KeyCodeMap.swift" \
  "$SCRIPT_DIR/Sources/LanDiscovery.swift" \
  "$SCRIPT_DIR/Sources/MacInputEngine.swift" \
  "$SCRIPT_DIR/Sources/ClipboardAndFiles.swift" \
  "$SCRIPT_DIR/Sources/NetworkController.swift" \
  "$SCRIPT_DIR/Sources/AppMain.swift" \
  -o "$APP_BUNDLE/Contents/MacOS/BClick"

chmod +x "$APP_BUNDLE/Contents/MacOS/BClick"

echo "=== Generating BClick.icns from Coral BC PNG ==="
ICON_SRC="$REPO_ROOT/src/BClick.App/Assets/Images/bclick-icon.png"
ICONSET="$BUILD_DIR/BClick.iconset"
mkdir -p "$ICONSET"
for sz in 16 32 128 256 512; do
  sips -z $sz $sz "$ICON_SRC" --out "$ICONSET/icon_${sz}x${sz}.png" >/dev/null
  dbl=$((sz * 2))
  sips -z $dbl $dbl "$ICON_SRC" --out "$ICONSET/icon_${sz}x${sz}@2x.png" >/dev/null
done
iconutil -c icns "$ICONSET" -o "$APP_BUNDLE/Contents/Resources/BClick.icns"

echo "=== Copying Info.plist & Signing App Bundle ==="
sed "s/<string>2.5.1<\/string>/<string>${VERSION}<\/string>/g" "$SCRIPT_DIR/Resources/Info.plist" > "$APP_BUNDLE/Contents/Info.plist"
codesign --force --deep --sign - "$APP_BUNDLE"

echo "=== Building DMG Disk Image ==="
cp -R "$APP_BUNDLE" "$DMG_STAGE/BClick.app"
ln -s /Applications "$DMG_STAGE/Applications"
cp "$REPO_ROOT/LICENSE" "$DMG_STAGE/LICENSE.txt"

rm -f "$DMG_PATH"
hdiutil create \
  -volname "BClick v${VERSION}" \
  -srcfolder "$DMG_STAGE" \
  -ov \
  -format UDZO \
  "$DMG_PATH"

echo "=== Done! ==="
ls -lh "$DMG_PATH"
