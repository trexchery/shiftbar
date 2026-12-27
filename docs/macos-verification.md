# macOS verification

What the repository's workflows run for the macOS app. Pass counts and build results belong to a specific commit and workflow run: read them from the run, not from this page.

## CI jobs

- **CI, `macos-keychain`** (pull requests and pushes to `main`; docs-only changes skip it): the engine's whole C# suite and the app's own tests (`dock/Shiftbar.Mac.Tests`) on a macOS runner, with synthetic credentials. **`test`** runs the app's tests on Linux too: its decisions and its layout need no Mac.
- **macOS application, `backend`** (pull requests to `main` that change more than docs, `v*` tags, manual dispatch): the suite of what the app shares with the Windows tray and of its reach into Mac terminals (`dock/Shiftbar.Backend.Tests`). TRX files are uploaded as `macos-verification`.
- **macOS application, `apple-silicon`**: `macos/build-macos.sh`. It compiles the app and the engine for `osx-arm64`, signs the bundle ad hoc and checks `codesign --verify --deep --strict`. Then `macos/smoke.sh` starts the real app under an empty home until it has read the accounts through the bundled engine and drawn its panel. The zip, disk image and checksums are uploaded as `shiftbar-macos-arm64` (30 days).

All of it runs on synthetic accounts and temporary homes.

## Not verified

- No real Claude credentials or inference were used. Interactive OAuth consent and a full logout and login cycle are untested.
- Interactive behavior of the menu bar, macOS's questions (Keychain, notifications, controlling another app), Terminal launching and launch at login need a person at a Mac. `dotnet publish dock/Shiftbar.Mac -c Release -r osx-arm64 -p:Proof=true` makes a build that clicks through the whole app by itself ([how](mac-native.md#seeing-it-work)).
- Builds are ad hoc signed. Developer ID signing and notarization need credentials the project does not have.
- Typing into real Terminal and iTerm windows; it is off until it has been tried.
