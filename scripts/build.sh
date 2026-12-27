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
mkdir -p "$IME_INSTALL_DIR" "$HOME/Library/Caches"
# Stage outside ~/Library/Input Methods/ and swap atomically so imklaunchagent's FSEvents
# watcher never observes a missing or half-written bundle (which can permanently poison its
# in-memory CFBundle cache for this login session).
IME_STAGE_DIR="$(mktemp -d "$HOME/Library/Caches/com.voicemore.ime-stage.XXXXXX")"
trap 'rm -rf "$IME_STAGE_DIR"' EXIT
ditto "$IME_SRC" "$IME_STAGE_DIR/VoiceMoreIME.app"
swift - "$IME_STAGE_DIR/VoiceMoreIME.app" "$IME_INSTALL_APP" <<'SWIFT'
import Foundation

let fm = FileManager.default
let stagedURL = URL(fileURLWithPath: CommandLine.arguments[1])
let destURL = URL(fileURLWithPath: CommandLine.arguments[2])
if fm.fileExists(atPath: destURL.path) {
    _ = try fm.replaceItemAt(destURL, withItemAt: stagedURL)
} else {
    try fm.moveItem(at: stagedURL, to: destURL)
}
SWIFT
rm -rf "$IME_STAGE_DIR"
trap - EXIT

LSREGISTER="/System/Library/Frameworks/CoreServices.framework/Frameworks/LaunchServices.framework/Support/lsregister"
for dup in \
  "$ROOT_DIR"/DerivedData/Build/Products/*/Voice\ More.app/Contents/Resources/VoiceMoreIME.app \
  "$ROOT_DIR"/DerivedData/Build/Products/*/Voice\ More.app \
  "$ROOT_DIR"/DerivedData/Build/Products/*/VoiceMoreIME.app \
  "$ROOT_DIR"/build/Voice\ More.app \
  "$ROOT_DIR"/build/*/Voice\ More.app; do
  if [ -d "$dup" ]; then
    "$LSREGISTER" -u "$dup" >/dev/null 2>&1 || true
    rm -rf "$dup"
  fi
done
rm -rf "$ROOT_DIR/build"

"$LSREGISTER" -f "$INSTALL_APP" >/dev/null 2>&1 || true
"$LSREGISTER" -f "$IME_INSTALL_APP" >/dev/null 2>&1 || true

echo "==> Launching VoiceMoreIME in background..."
open -g "$IME_INSTALL_APP" >/dev/null 2>&1 || true

# Wait past imklaunchagent's 2-second FSEvents coalesce window before registering so any
# daemon-triggered IntlDataCache rebuild settles before our authoritative TIS registration.
sleep 2.5

echo "==> Registering VoiceMoreIME with macOS Text Input Services..."
"$INSTALL_APP/Contents/MacOS/Voice More" --register-ime || true
swift - <<'SWIFT' || true
import Carbon
import Foundation

let id = "com.voicemore.inputmethod.VoiceMore"
let filter = [kTISPropertyInputSourceID: id] as CFDictionary
let enabledList = (TISCreateInputSourceList(filter, false)?.takeRetainedValue() as? [TISInputSource]) ?? []
let sourceType: String = enabledList.first.flatMap { source in
    guard let ptr = TISGetInputSourceProperty(source, kTISPropertyInputSourceType) else { return nil }
    return Unmanaged<CFString>.fromOpaque(ptr).takeUnretainedValue() as String
} ?? "<none>"
print("    VoiceMoreIME enabled in fresh TIS check: \(!enabledList.isEmpty) (type=\(sourceType))")
SWIFT

echo "==> Installed: $INSTALL_APP"
codesign -dv -r - "$INSTALL_APP" 2>&1 | grep -E "Authority|TeamIdentifier|designated" || true
