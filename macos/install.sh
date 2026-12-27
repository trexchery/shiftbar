#!/bin/bash
# One command from a checkout, which it builds first: bash macos/install.sh
# Or: bash macos/install.sh /path/to/shiftbar-macos-arm64.zip
set -euo pipefail
[[ "$(uname -s)" == Darwin && "$(uname -m)" == arm64 ]] || { echo 'Shiftbar requires Apple Silicon macOS.' >&2; exit 1; }
ROOT="$(cd "$(dirname "$0")/.." && pwd)"
ARCHIVE="${1:-$ROOT/dist/shiftbar-macos-arm64.zip}"
if [[ $# == 0 ]]; then # always anew: an archive from before the last `git pull` is an older version
    xcode-select -p >/dev/null 2>&1 || { echo "Building needs Apple's command line tools: run xcode-select --install first." >&2; exit 1; }
    if ! command -v dotnet >/dev/null; then
        command -v brew >/dev/null || { echo 'Building needs the .NET 8 SDK: https://dotnet.microsoft.com/download, or Homebrew (https://brew.sh), which then gets it.' >&2; exit 1; }
        brew install --cask dotnet-sdk@8
    fi
    bash "$ROOT/macos/build-macos.sh"
fi
[[ -f "$ARCHIVE.sha256" ]] || { echo "Missing checksum: $ARCHIVE.sha256" >&2; exit 1; }
(cd "$(dirname "$ARCHIVE")" && shasum -a 256 -c "$(basename "$ARCHIVE").sha256")
DEST="${SHIFTBAR_INSTALL_DIR:-$HOME/Applications}"
# macOS would bring the running one to the front, not start the new one.
if pgrep -f "^$DEST/Shiftbar.app/Contents/MacOS/Shiftbar( menubar)?$" >/dev/null; then
    echo 'Shiftbar is running. Quit it (menu bar, Quit), then run this again.' >&2
    exit 1
fi
mkdir -p "$DEST"
STAGE="$(mktemp -d "${TMPDIR:-/tmp}/shiftbar-install.XXXXXX")"
trap 'rm -rf "$STAGE"' EXIT
ditto -x -k "$ARCHIVE" "$STAGE"
APP="$STAGE/Shiftbar.app"
codesign --verify --deep --strict "$APP"
# Preserve a previous install for recovery if copying is interrupted.
if [[ -d "$DEST/Shiftbar.app" ]]; then
    mv "$DEST/Shiftbar.app" "$DEST/Shiftbar.previous.$(date +%Y%m%d%H%M%S).app"
fi
ditto "$APP" "$DEST/Shiftbar.app"
echo "Installed $DEST/Shiftbar.app"
echo 'To have it start by itself, turn on Start at login in its settings.'
open "$DEST/Shiftbar.app"
