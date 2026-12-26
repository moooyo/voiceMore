#!/usr/bin/env bash
set -euo pipefail

ROOT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$ROOT_DIR"

export DEVELOPER_DIR="${DEVELOPER_DIR:-/Applications/Xcode.app/Contents/Developer}"

xcodegen generate
xcodebuild \
  -project VoiceMore.xcodeproj \
  -scheme VoiceMore \
  -configuration Debug \
  -derivedDataPath "$ROOT_DIR/DerivedData" \
  -destination "platform=macOS,arch=arm64" \
  test
