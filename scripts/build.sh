#!/usr/bin/env bash
set -euo pipefail

ROOT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$ROOT_DIR"

CONFIG="${1:-Release}"
INSTALL_APP="/Applications/Voice More.app"
export DEVELOPER_DIR="${DEVELOPER_DIR:-/Applications/Xcode.app/Contents/Developer}"

echo "==> Generating Xcode project via xcodegen..."
xcodegen generate

echo "==> Building VoiceMore ($CONFIG) with Apple Development signing..."
xcodebuild \
  -project VoiceMore.xcodeproj \
  -scheme VoiceMore \
  -configuration "$CONFIG" \
  -derivedDataPath "$ROOT_DIR/DerivedData" \
  -destination "platform=macOS,arch=arm64" \
  build

APP_SRC="$ROOT_DIR/DerivedData/Build/Products/$CONFIG/Voice More.app"

if pgrep -x "Voice More" >/dev/null 2>&1; then
  echo "==> Stopping running Voice More before install..."
  pkill -x "Voice More" || true
  sleep 0.5
fi

echo "==> Installing to $INSTALL_APP..."
rm -rf "$INSTALL_APP"
ditto "$APP_SRC" "$INSTALL_APP"

LSREGISTER="/System/Library/Frameworks/CoreServices.framework/Frameworks/LaunchServices.framework/Support/lsregister"
for dup in "$ROOT_DIR"/DerivedData/Build/Products/*/Voice\ More.app "$ROOT_DIR"/build/Voice\ More.app "$ROOT_DIR"/build/*/Voice\ More.app; do
  if [ -d "$dup" ]; then
    "$LSREGISTER" -u "$dup" >/dev/null 2>&1 || true
    rm -rf "$dup"
  fi
done
rm -rf "$ROOT_DIR/build"

"$LSREGISTER" -f "$INSTALL_APP" >/dev/null 2>&1 || true

echo "==> Installed: $INSTALL_APP"
codesign -dv -r - "$INSTALL_APP" 2>&1 | grep -E "Authority|TeamIdentifier|designated" || true
