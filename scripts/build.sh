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

echo "==> Building VoiceMoreIME ($CONFIG)..."
xcodebuild \
  -project VoiceMore.xcodeproj \
  -scheme VoiceMoreIME \
  -configuration "$CONFIG" \
  -derivedDataPath "$ROOT_DIR/DerivedData" \
  -destination "platform=macOS,arch=arm64" \
  build

APP_SRC="$ROOT_DIR/DerivedData/Build/Products/$CONFIG/Voice More.app"
IME_SRC="$ROOT_DIR/DerivedData/Build/Products/$CONFIG/VoiceMoreIME.app"
IME_INSTALL_DIR="$HOME/Library/Input Methods"
IME_INSTALL_APP="$IME_INSTALL_DIR/VoiceMoreIME.app"

if pgrep -x "Voice More" >/dev/null 2>&1; then
  echo "==> Stopping running Voice More before install..."
  pkill -x "Voice More" || true
  sleep 0.5
fi

if pgrep -x "VoiceMoreIME" >/dev/null 2>&1; then
  echo "==> Stopping running VoiceMoreIME before install..."
  pkill -x "VoiceMoreIME" || true
  sleep 0.3
fi

echo "==> Installing to $INSTALL_APP..."
rm -rf "$INSTALL_APP"
ditto "$APP_SRC" "$INSTALL_APP"

echo "==> Installing companion Input Method to $IME_INSTALL_APP..."
mkdir -p "$IME_INSTALL_DIR"
rm -rf "$IME_INSTALL_APP"
ditto "$IME_SRC" "$IME_INSTALL_APP"

LSREGISTER="/System/Library/Frameworks/CoreServices.framework/Frameworks/LaunchServices.framework/Support/lsregister"
for dup in "$ROOT_DIR"/DerivedData/Build/Products/*/Voice\ More.app "$ROOT_DIR"/DerivedData/Build/Products/*/VoiceMoreIME.app "$ROOT_DIR"/build/Voice\ More.app "$ROOT_DIR"/build/*/Voice\ More.app; do
  if [ -d "$dup" ]; then
    "$LSREGISTER" -u "$dup" >/dev/null 2>&1 || true
    rm -rf "$dup"
  fi
done
rm -rf "$ROOT_DIR/build"

"$LSREGISTER" -f "$INSTALL_APP" >/dev/null 2>&1 || true
"$LSREGISTER" -f "$IME_INSTALL_APP" >/dev/null 2>&1 || true

echo "==> Registering VoiceMoreIME with macOS Text Input Services..."
swift - "$IME_INSTALL_APP" <<'SWIFT' || true
import Carbon
import Foundation

let url = URL(fileURLWithPath: CommandLine.arguments[1])
let reg = TISRegisterInputSource(url as CFURL)
print("    TISRegisterInputSource: \(reg)")
for id in ["com.voicemore.inputmethod.VoiceMore"] {
    let filter = [kTISPropertyInputSourceID: id] as CFDictionary
    if let list = TISCreateInputSourceList(filter, true)?.takeRetainedValue() as? [TISInputSource],
       let src = list.first {
        let en = TISEnableInputSource(src)
        print("    TISEnableInputSource(\(id)): \(en)")
    }
}
SWIFT

echo "==> Launching VoiceMoreIME in background..."
open -g "$IME_INSTALL_APP" >/dev/null 2>&1 || true

echo "==> Installed: $INSTALL_APP"
codesign -dv -r - "$INSTALL_APP" 2>&1 | grep -E "Authority|TeamIdentifier|designated" || true
