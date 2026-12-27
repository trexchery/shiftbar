#!/bin/bash
# The native Apple Silicon app: one C# program with the menu bar item, the panel and the backend, and the engine beside it.
# Writes dist/shiftbar-macos-arm64.zip and .dmg, each with its .sha256.
set -euo pipefail
ROOT="$(cd "$(dirname "$0")/.." && pwd)"
cd "$ROOT"
if [[ "$(uname -s)" != Darwin || "$(uname -m)" != arm64 ]]; then
    echo 'Build on Apple Silicon macOS (or use the macOS workflow artifact).' >&2
    exit 1
fi
for tool in dotnet sips iconutil codesign ditto hdiutil vtool; do
    command -v "$tool" >/dev/null || { echo "Missing build tool: $tool" >&2; exit 1; }
done
BUILD="$ROOT/build/macos"
DIST="$ROOT/dist"
APP="$BUILD/Shiftbar.app"
mkdir -p "$BUILD" "$DIST"
# Clean only these generated folders, so rebuilds cannot retain old code.
rm -rf "$APP" "$BUILD/app" "$BUILD/engine"
VERSION="$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' dock/Shiftbar.Mac/Shiftbar.Mac.csproj)"
# Without this the linker writes this Mac's own macOS into both programs, and Finder opens them on none that is older.
MACOSX_DEPLOYMENT_TARGET="$(plutil -extract LSMinimumSystemVersion raw -o - macos/Info.plist)"
export MACOSX_DEPLOYMENT_TARGET
dotnet publish dock/Shiftbar.Mac/Shiftbar.Mac.csproj -c Release -r osx-arm64 --nologo -o "$BUILD/app"
dotnet publish dock/Cswap.Cli/Cswap.Cli.csproj -c Release -r osx-arm64 --nologo -o "$BUILD/engine"
ICONSET="$BUILD/shiftbar.iconset"
mkdir -p "$ICONSET" "$APP/Contents/MacOS" "$APP/Contents/Resources/licenses"
for size in 16 32 128 256 512; do
    sips -z "$size" "$size" assets/shiftbar.png --out "$ICONSET/icon_${size}x${size}.png" >/dev/null
    double=$((size * 2))
    sips -z "$double" "$double" assets/shiftbar.png --out "$ICONSET/icon_${size}x${size}@2x.png" >/dev/null
done
iconutil -c icns "$ICONSET" -o "$APP/Contents/Resources/shiftbar.icns"
sed "s/@VERSION@/$VERSION/g" macos/Info.plist > "$APP/Contents/Info.plist"
plutil -lint "$APP/Contents/Info.plist" >/dev/null
printf 'APPL????' > "$APP/Contents/PkgInfo"
# Only the two programs: their debug symbols stay behind.
ditto "$BUILD/app/Shiftbar" "$APP/Contents/MacOS/Shiftbar"
ditto "$BUILD/engine/cswap" "$APP/Contents/MacOS/cswap"
ditto assets/shiftbar.png "$APP/Contents/Resources/shiftbar.png"
ditto LICENSE "$APP/Contents/Resources/LICENSE"
DOTNET="$(dirname "$(dotnet --list-sdks | tail -1 | sed 's/.*\[\(.*\)\]/\1/')")"
for name in LICENSE.txt ThirdPartyNotices.txt; do
    ditto "$DOTNET/$name" "$APP/Contents/Resources/licenses/dotnet-$name"
done
for program in Shiftbar cswap; do
    OLDEST="$(vtool -show-build "$APP/Contents/MacOS/$program" | awk '$1 == "minos" { print $2 }')"
    [[ "$OLDEST" == "$MACOSX_DEPLOYMENT_TARGET" ]] || { echo "$program is for macOS $OLDEST, not $MACOSX_DEPLOYMENT_TARGET and later." >&2; exit 1; }
done
chmod +x "$APP/Contents/MacOS/Shiftbar" "$APP/Contents/MacOS/cswap"
codesign --force --sign - "$APP/Contents/MacOS/cswap"
codesign --force --sign - "$APP"
codesign --verify --deep --strict "$APP"
bash macos/smoke.sh "$APP"
ditto -c -k --sequesterRsrc --keepParent "$APP" "$DIST/shiftbar-macos-arm64.zip"
STAGE="$(mktemp -d "$BUILD/dmg.XXXXXX")"
trap 'rm -rf "$STAGE"' EXIT
ditto "$APP" "$STAGE/Shiftbar.app"
ln -s /Applications "$STAGE/Applications"
hdiutil create -ov -quiet -format UDZO -volname 'Shiftbar' -srcfolder "$STAGE" "$DIST/shiftbar-macos-arm64.dmg"
cd "$DIST"
shasum -a 256 shiftbar-macos-arm64.zip > shiftbar-macos-arm64.zip.sha256
shasum -a 256 shiftbar-macos-arm64.dmg > shiftbar-macos-arm64.dmg.sha256
echo "Built $APP and dist/shiftbar-macos-arm64.{zip,dmg}"
