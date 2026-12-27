# Security policy

Please report vulnerabilities privately through GitHub:
**Security → Report a vulnerability** on this repository. Don't open a public issue.

Include what you found, how to reproduce it, and what an attacker could do with it.
Never include real access tokens, refresh tokens or credential files. Use made-up values.

In scope: Shiftbar's tray and menu bar apps, the bundled cswap engine, the build pipeline and release artifacts.
Bugs in Claude Code itself belong with Anthropic.

## What Shiftbar keeps, and where

- Account credentials stay on your machine: sealed with DPAPI on Windows, in the Keychain on macOS, and never in Git, logs or CI output.
- There is no telemetry, cloud sync or proxy. The bundled engine's network calls are each provider's own usage and token requests (for the CLIs you use) and, when you run `cswap` yourself in a terminal, a look for a new release on GitHub. The app's own look for a new version is under [Updates](#updates). After a switch with **Reconnect Remote Control** on, your own `claude` is asked (Haiku, on the account now in use) for a tab name for each reconnected window, from its last eight prompts.  On Windows, after a switch with **Reconnect Remote Control** on, your own `claude` is asked (Haiku, on the account now in use) for a tab name for each reconnected window, from its last eight prompts. 
- If you connect another computer, the two talk directly over your local network (TCP and UDP port 48731, or 48733 or 48735 where that is taken; UDP 48732 only while you connect them), encrypted with a key that only they have. While you are choosing one, and only then, Shiftbar asks the local network which Macs and PCs are there (mDNS and WS-Discovery questions, and to a PC that answers, its name); it sends nothing about you with that and keeps no list. **Either can then run commands on the other as you**, so connect only computers that are yours. Nothing listens before you connect one, and **Remove** ends it. Computers added by their SSH name are reached over your SSH.
- On macOS a Claude login too long for one line of the `security` tool (one with several MCP servers in it) is handed to it as an argument, which other programs of your own account can see for an instant. So is what a Terminal tab shows, to Terminal's own scripting, right before Shiftbar types there.
- Releases are unsigned (macOS builds are ad hoc signed, not notarized), so Windows and macOS warn on first open. Every download has a `.sha256` checksum: verify it before running.
- On Windows, **Install Shiftbar** writes for your user only: `%LOCALAPPDATA%\Programs\shiftbar`, a Start menu shortcut and one entry under `HKCU\...\Uninstall`. No administrator, no service. The installed files no longer carry Windows' mark of a download, so it does not ask again at each start. Uninstalling takes these out again ([what else it undoes](docs/guide.md#removing-shiftbar)).
- **Report a problem** sends nothing. It copies a short text to your clipboard, shows it, and opens an empty issue page only when you click. Names, addresses, folders and anything like a token are replaced by rules that can miss something: read the text before you post it.

## Updates

With **Tell me about new versions** on (the default), the app asks `api.github.com` for the latest release shortly after it starts and then once a day. The request is anonymous, says only `User-Agent: Shiftbar`, and carries nothing about you or your computer; GitHub sees your IP address, as with any visit. Off: the app makes no such request.

Nothing is downloaded until you click **Update**. The download comes over HTTPS from `github.com` or GitHub's file hosts only, and its size, SHA-256 and version must match what the same release says. Nothing in it can be written outside Shiftbar's folder (on macOS, outside the new app). These addresses are part of the program: no setting, file or environment variable changes them.

On macOS the download is the whole app, unpacked beside the old one. Before anything changes, its bundle identifier must be Shiftbar's, no link in it may lead out of it, `codesign --verify --deep --strict` must pass and both its programs must start. The app is **ad hoc signed**: that check shows the bundle is whole, not who made it. The two then change places in one step (`renamex_np`), and the old one comes back unless the new one says that it runs. If the new version does not run at all and the old one is stopped in the very minute it waits for it (a power cut), download the app again.

**The quarantine mark.** macOS marks files that a browser or another program which marks its downloads saved, and checks a marked app with Gatekeeper, which refuses one that is not notarized. Shiftbar is no such program: what it downloads gets no mark, and before the swap it removes `com.apple.quarantine` from the new app in case the archive carried one. **So macOS does not ask about an updated app, and Gatekeeper does not look at it.** What stands for that is the checks above and your click on **Update**; without this every update would end at a refused app. The mark on your first download is yours to clear ([how](docs/guide.md)).

**That is not a signature.** It shows the file arrived as GitHub holds it. It does not show who made it: someone able to publish a release on the repository (a stolen maintainer account or token, a compromised build) or to publish as GitHub could ship you a program of their choosing, with a matching checksum. If that is not enough for you, turn the notice off and build from source.
