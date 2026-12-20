#!/bin/zsh
set -euo pipefail

DIR="$(cd "$(dirname "$0")" && pwd)"
OUT_DIR="${1:-$DIR/build}"
BUNDLE="$OUT_DIR/RemoteTalkMic.driver"

rm -rf "$BUNDLE"
mkdir -p "$BUNDLE/Contents/MacOS"
cp "$DIR/Info.plist" "$BUNDLE/Contents/Info.plist"

clang -O2 -Wall -Wextra \
    -arch arm64 \
    -mmacosx-version-min=13.0 \
    -bundle \
    -framework CoreAudio \
    -framework CoreFoundation \
    "$DIR/RemoteTalkMic.c" \
    -o "$BUNDLE/Contents/MacOS/RemoteTalkMic"

SIGN_ID="-"
if security find-identity -v -p codesigning 2>/dev/null | grep -q "Developer ID Application:"; then
    SIGN_ID="$(security find-identity -v -p codesigning | grep "Developer ID Application:" | head -n 1 | sed -E 's/.*"([^"]+)".*/\1/')"
fi

xattr -cr "$BUNDLE"
codesign --force --deep --sign "$SIGN_ID" "$BUNDLE"
codesign --verify --deep --strict "$BUNDLE"

printf 'Built %s (signed with: %s)\n' "$BUNDLE" "$SIGN_ID"
