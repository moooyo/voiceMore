#!/usr/bin/env bash
set -euo pipefail

ROOT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$ROOT_DIR"

CONFIG="${1:-Debug}"
export DEVELOPER_DIR="${DEVELOPER_DIR:-/Applications/Xcode.app/Contents/Developer}"

echo "==> Generating Xcode project via xcodegen..."
xcodegen generate

echo "==> Building VoiceMore ($CONFIG)..."
xcodebuild \
  -project VoiceMore.xcodeproj \
  -scheme VoiceMore \
  -configuration "$CONFIG" \
  -derivedDataPath "$ROOT_DIR/DerivedData" \
  -destination "platform=macOS,arch=arm64" \
  build

APP_SRC="$ROOT_DIR/DerivedData/Build/Products/$CONFIG/Voice More.app"
mkdir -p "$ROOT_DIR/build"
rm -rf "$ROOT_DIR/build/Voice More.app"
ditto "$APP_SRC" "$ROOT_DIR/build/Voice More.app"

echo "==> Built: $ROOT_DIR/build/Voice More.app"
