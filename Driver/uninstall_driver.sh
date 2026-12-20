#!/bin/zsh
set -euo pipefail

DEST="/Library/Audio/Plug-Ins/HAL/RemoteTalkMic.driver"
if [[ -d "$DEST" ]]; then
    rm -rf "$DEST"
    launchctl kickstart -kp system/com.apple.audio.coreaudiod || killall -9 coreaudiod || true
    echo "Removed $DEST and restarted coreaudiod."
else
    echo "RemoteTalkMic.driver is not installed."
fi
