#!/bin/zsh
set -euo pipefail

DIR="$(cd "$(dirname "$0")" && pwd)"
DRIVER_SRC="${1:-$DIR/RemoteTalkMic.driver}"
DEST="/Library/Audio/Plug-Ins/HAL/RemoteTalkMic.driver"

if [[ ! -d "$DRIVER_SRC" ]]; then
    echo "Driver bundle not found: $DRIVER_SRC" >&2
    exit 1
fi

rm -rf "$DEST"
cp -R "$DRIVER_SRC" "$DEST"
chown -R root:wheel "$DEST"
find "$DEST" -type d -exec chmod 755 {} +
find "$DEST" -type f -exec chmod 644 {} +
chmod 755 "$DEST/Contents/MacOS/RemoteTalkMic"
xattr -cr "$DEST" 2>/dev/null || true

launchctl kickstart -kp system/com.apple.audio.coreaudiod || killall -9 coreaudiod || true
echo "Installed $DEST and restarted coreaudiod."
