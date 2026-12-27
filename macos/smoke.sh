#!/bin/bash
# The built app started for real, without a login: bash macos/smoke.sh /path/to/Shiftbar.app
# An empty home of its own; the engine in the bundle answers the backend within the app, and the panel is drawn once.
set -euo pipefail
APP="$(cd "$1" && pwd)/Contents/MacOS"
ROOT="$(mktemp -d "${TMPDIR:-/tmp}/shiftbar-smoke.XXXXXX")"
trap 'rm -rf "$ROOT"' EXIT
ROOT="$(cd "$ROOT" && pwd -P)"
alone() {
    env -i PATH="$PATH" TMPDIR="$ROOT" HOME="$ROOT" CLAUDE_CONFIG_DIR="$ROOT/claude" SHIFTBAR_DATA="$ROOT/data" SHIFTBAR_SMOKE_HOME="$ROOT" "$@"
}
alone "$APP/cswap" --version
alone "$APP/Shiftbar" --version
alone "$APP/Shiftbar" --engine --version # what an older version's terminals and login items call
# It ends by itself after 20 seconds at most.
SAID="$(alone "$APP/Shiftbar" --native-smoke 2>&1)" || { echo "$SAID" >&2; exit 1; }
echo "$SAID"
grep -q 'Native menu bar, backend bridge and bundled credential engine: passed' <<< "$SAID"
