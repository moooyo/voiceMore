#!/usr/bin/env bash
set -euo pipefail

# Builds a single self-contained arm64 static library (ThirdParty/WebRTCAEC3/lib/libvoicemore_aec3.a)
# from upstream webrtc-audio-processing v2.1 + ThirdParty/WebRTCAEC3/src/voicemore_aec3.cpp.
#
# Usage:
#   ./scripts/build_aec3_lib.sh [/path/to/webrtc-audio-processing-checkout]

ROOT_DIR="$(cd "$(dirname "$0")/.." && pwd)"
THIRD_PARTY="$ROOT_DIR/ThirdParty/WebRTCAEC3"
SRC_DIR="${1:-}"
WORK_DIR=""

if [[ -z "$SRC_DIR" ]]; then
  WORK_DIR="$(mktemp -d)"
  trap 'rm -rf "$WORK_DIR"' EXIT
  SRC_DIR="$WORK_DIR/webrtc-audio-processing"
  echo "==> Cloning webrtc-audio-processing v2.1..."
  git clone --depth 1 --branch v2.1 \
    https://gitlab.freedesktop.org/pulseaudio/webrtc-audio-processing.git "$SRC_DIR"
fi

BUILD_DIR="$SRC_DIR/build-mac26"
if [[ ! -f "$BUILD_DIR/webrtc/modules/audio_processing/libwebrtc-audio-processing-2.a" ]]; then
  echo "==> Building webrtc-audio-processing v2.1 (arm64 macOS 26.0 static release)..."
  meson setup "$BUILD_DIR" "$SRC_DIR" \
    --default-library=static \
    --buildtype=release \
    -Dcpp_std=c++17 \
    -Dc_args="-mmacosx-version-min=26.0" \
    -Dcpp_args="-mmacosx-version-min=26.0"
  ninja -C "$BUILD_DIR"
fi

OUT_LIB_DIR="$THIRD_PARTY/lib"
mkdir -p "$OUT_LIB_DIR"
TMP_OBJ_DIR="$(mktemp -d)"
trap 'rm -rf "$TMP_OBJ_DIR" ${WORK_DIR:+"$WORK_DIR"}' EXIT

echo "==> Compiling voicemore_aec3.cpp..."
clang++ -std=c++17 -O3 -arch arm64 -mmacosx-version-min=26.0 \
  -fvisibility=hidden \
  -DWEBRTC_POSIX -DWEBRTC_MAC -DWEBRTC_APM_DEBUG_DUMP=0 \
  -I"$THIRD_PARTY/include" \
  -I"$SRC_DIR/webrtc" \
  -I"$SRC_DIR/subprojects/abseil-cpp-20240722.0" \
  -c "$THIRD_PARTY/src/voicemore_aec3.cpp" \
  -o "$TMP_OBJ_DIR/voicemore_aec3.o"

echo "==> Creating dead-stripped single-object static archive..."
ld -r -arch arm64 \
  -exported_symbol _voicemore_aec3_create \
  -exported_symbol _voicemore_aec3_destroy \
  -exported_symbol _voicemore_aec3_reset \
  -exported_symbol _voicemore_aec3_process_frame \
  "$TMP_OBJ_DIR/voicemore_aec3.o" \
  "$BUILD_DIR/webrtc/modules/audio_processing/libwebrtc-audio-processing-2.a" \
  "$BUILD_DIR"/subprojects/abseil-cpp-20240722.0/*.a \
  -o "$TMP_OBJ_DIR/voicemore_aec3_merged.o"

strip -x "$TMP_OBJ_DIR/voicemore_aec3_merged.o"
rm -f "$OUT_LIB_DIR/libvoicemore_aec3.a"
libtool -static -o "$OUT_LIB_DIR/libvoicemore_aec3.a" "$TMP_OBJ_DIR/voicemore_aec3_merged.o"

echo "==> Built: $OUT_LIB_DIR/libvoicemore_aec3.a"
ls -lh "$OUT_LIB_DIR/libvoicemore_aec3.a"
nm -gU "$OUT_LIB_DIR/libvoicemore_aec3.a" | grep voicemore_aec3 || true
