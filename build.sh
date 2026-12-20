#!/bin/zsh
set -euo pipefail

ROOT="$(cd "$(dirname "$0")" && pwd)"
APP="$ROOT/RemoteTalk.app"
BUILD_DIR="$(mktemp -d "${TMPDIR:-/tmp}/remotetalk-build.XXXXXX")"
trap 'rm -rf "$BUILD_DIR"' EXIT
BUNDLE="$BUILD_DIR/RemoteTalk.app"
BINARY="$BUNDLE/Contents/MacOS/RemoteTalk"

mkdir -p "$BUNDLE/Contents/MacOS" "$BUNDLE/Contents/Resources"
cp "$ROOT/Info.plist" "$BUNDLE/Contents/Info.plist"
cp "$ROOT/Resources/RemoteControl.jpeg" "$BUNDLE/Contents/Resources/RemoteControl.jpeg"
cp "$ROOT/Resources/AppIcon.icns" "$BUNDLE/Contents/Resources/AppIcon.icns"
chmod 644 "$BUNDLE/Contents/Resources/RemoteControl.jpeg" "$BUNDLE/Contents/Resources/AppIcon.icns"

# Build the bundled RemoteTalkMic CoreAudio HAL virtual microphone driver
if [[ -f "$ROOT/Driver/build_driver.sh" ]]; then
    DRIVER_OUT="$BUILD_DIR/driver"
    "$ROOT/Driver/build_driver.sh" "$DRIVER_OUT"
    mkdir -p "$BUNDLE/Contents/Resources/Driver"
    cp -R "$DRIVER_OUT/RemoteTalkMic.driver" "$BUNDLE/Contents/Resources/Driver/RemoteTalkMic.driver"
    cp "$ROOT/Driver/install_driver.sh" "$BUNDLE/Contents/Resources/Driver/install_driver.sh"
    cp "$ROOT/Driver/uninstall_driver.sh" "$BUNDLE/Contents/Resources/Driver/uninstall_driver.sh"
    chmod 755 "$BUNDLE/Contents/Resources/Driver/install_driver.sh" "$BUNDLE/Contents/Resources/Driver/uninstall_driver.sh"
fi

swiftc -O \
    -target arm64-apple-macos13.0 \
    -framework Cocoa \
    -framework CoreGraphics \
    -framework ApplicationServices \
    -framework IOKit \
    -framework SwiftUI \
    -framework CoreBluetooth \
    -framework CoreAudio \
    -framework AudioToolbox \
    "$ROOT/KeyBridge.swift" \
    "$ROOT/WeTypeVoiceDetector.swift" \
    "$ROOT/ATVVRemoteClient.swift" \
    "$ROOT/VirtualAudioRouter.swift" \
    "$ROOT/RemotePasteRelay.swift" \
    "$ROOT/SettingsUI.swift" \
    "$ROOT/main.swift" \
    -o "$BINARY"

xattr -cr "$BUNDLE"
codesign --force --sign - "$BUNDLE"
codesign --verify --deep --strict "$BUNDLE"

ZIP=""
if [[ "${1:-}" == "--package" ]]; then
    VERSION="$(/usr/libexec/PlistBuddy -c 'Print :CFBundleShortVersionString' "$BUNDLE/Contents/Info.plist")"
    ZIP="$BUILD_DIR/RemoteTalk-${VERSION}.zip"
    ditto -c -k --sequesterRsrc --keepParent "$BUNDLE" "$ZIP"

    VERIFY_DIR="$BUILD_DIR/verify"
    mkdir -p "$VERIFY_DIR"
    ditto -x -k "$ZIP" "$VERIFY_DIR"
    codesign --verify --deep --strict "$VERIFY_DIR/RemoteTalk.app"
fi

rm -rf "$APP"
mv "$BUNDLE" "$APP"

if [[ -n "$ZIP" ]]; then
    mkdir -p "$ROOT/dist"
    cp "$ZIP" "$ROOT/dist/RemoteTalk-${VERSION}.zip"
    printf '\nBuilt %s\nPackage: %s\n' "$APP" "$ROOT/dist/RemoteTalk-${VERSION}.zip"
else
    printf '\nBuilt %s\nRun with: open %s\n' "$APP" "$APP"
fi
