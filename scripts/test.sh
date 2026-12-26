#!/usr/bin/env bash
set -euo pipefail

ROOT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$ROOT_DIR"

export DEVELOPER_DIR="${DEVELOPER_DIR:-/Applications/Xcode.app/Contents/Developer}"
LSREGISTER="/System/Library/Frameworks/CoreServices.framework/Frameworks/LaunchServices.framework/Support/lsregister"

cleanup_duplicate_apps() {
  for dup in \
    "$ROOT_DIR"/DerivedData/Build/Products/*/Voice\ More.app/Contents/Resources/VoiceMoreIME.app \
    "$ROOT_DIR"/DerivedData/Build/Products/*/Voice\ More.app \
    "$ROOT_DIR"/DerivedData/Build/Products/*/VoiceMoreIME.app; do
    if [ -d "$dup" ]; then
      "$LSREGISTER" -u "$dup" >/dev/null 2>&1 || true
      rm -rf "$dup"
    fi
  done
  if [ -d "/Applications/Voice More.app" ]; then
    "$LSREGISTER" -f "/Applications/Voice More.app" >/dev/null 2>&1 || true
  fi
  if [ -d "$HOME/Library/Input Methods/VoiceMoreIME.app" ]; then
    "$LSREGISTER" -f "$HOME/Library/Input Methods/VoiceMoreIME.app" >/dev/null 2>&1 || true
  fi
}
trap cleanup_duplicate_apps EXIT

xcodegen generate
xcodebuild \
  -project VoiceMore.xcodeproj \
  -scheme VoiceMore \
  -configuration Debug \
  -derivedDataPath "$ROOT_DIR/DerivedData" \
  -destination "platform=macOS,arch=arm64" \
  test
