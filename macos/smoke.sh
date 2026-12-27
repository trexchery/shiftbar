#!/bin/bash
# The built app started for real, without a login: bash macos/smoke.sh /path/to/Shiftbar.app
# An empty home of its own; the engine in the bundle answers the backend within the app, and the panel is drawn once.
set -euo pipefail
APP="$(cd "$1" && pwd)/Contents/MacOS"
ROOT="$(mktemp -d "${TMPDIR:-/tmp}/shiftbar-smoke.XXXXXX")"
trap 'rm -rf "$ROOT"' EXIT
ROOT="$(cd "$ROOT" && pwd -P)"
ALONE=(env -i PATH="$PATH" TMPDIR="$ROOT" HOME="$ROOT" CLAUDE_CONFIG_DIR="$ROOT/claude" SHIFTBAR_DATA="$ROOT/data" SHIFTBAR_SMOKE_HOME="$ROOT")
"${ALONE[@]}" "$APP/cswap" --version
"${ALONE[@]}" "$APP/Shiftbar" --version
"${ALONE[@]}" "$APP/Shiftbar" --engine --version # what an older version's terminals and login items call
# It ends by itself after 20 seconds at most.
SAID="$("${ALONE[@]}" "$APP/Shiftbar" --native-smoke 2>&1)" || { echo "$SAID" >&2; exit 1; }
echo "$SAID"
grep -q 'Native menu bar, backend bridge and bundled credential engine: passed' <<< "$SAID"
# What the system refuses is said in words, not as the name of a message.
mkdir "$ROOT/shut"
chmod 500 "$ROOT/shut"
SAID="$("${ALONE[@]}" SHIFTBAR_DATA="$ROOT/shut/data" "$APP/Shiftbar" --native-smoke 2>&1)" && { echo 'It started without a folder to write to.' >&2; exit 1; }
grep -q 'is denied' <<< "$SAID" || { echo "$SAID" >&2; exit 1; }
# Told to end after a while (a logout, `kill`), it still quits in order: launchd starts one again that was killed. Its engine never
# answers, so that it does not end by itself; the small heap has the collector come by.
printf '#!/bin/bash\nexec sleep 30\n' > "$ROOT/engine"
chmod +x "$ROOT/engine"
"${ALONE[@]}" SHIFTBAR_ENGINE="$ROOT/engine" SHIFTBAR_ENGINE_ARGS='[]' DOTNET_GCgen0size=10000 "$APP/Shiftbar" --native-smoke > /dev/null 2>&1 &
sleep 5
kill -TERM $!
ENDED=0; wait $! || ENDED=$?
[[ $ENDED == 0 ]] || { echo "Told to end, it did not quit in order: $ENDED" >&2; exit 1; }
