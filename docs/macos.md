# Shiftbar on macOS

Shiftbar for macOS is a menu bar app for Apple Silicon (macOS 12 or later). It combines the cswap engine and its menu bar (accounts, switching, usage) with the same C# upkeep code the Windows tray uses for auto-switch, quota alerts and Auto-Prime. Windows Forms stays in the Windows project; the macOS backend links the shared sources directly, so there is one implementation of those policies.

Claude Code, Codex, Grok or Antigravity (whichever you use) are the only external tools. An installed app brings everything it runs on: the engine is one native program, the backend is .NET, the menu bar is Python; your Mac needs neither .NET nor Python.

## Install

From a source checkout on an Apple Silicon Mac:

```bash
bash macos/install.sh
```

The installer uses Homebrew to obtain missing build tools, builds the app, checks the archive checksum and the app signature, and installs `Shiftbar.app` under `~/Applications`. An earlier install is kept under a timestamped name. `SHIFTBAR_INSTALL_DIR` selects another destination.

To install a downloaded CI archive, extract the GitHub Actions artifact so the application zip and its `.sha256` file sit side by side, then run:

```bash
bash macos/install.sh /absolute/path/shiftbar-macos-arm64.zip
```

The [macOS application workflow](https://github.com/trexchery/shiftbar/actions/workflows/macos.yml) uploads the `shiftbar-macos-arm64` artifact (application zip, disk image, checksums) after its build job succeeds. It runs on pull requests to `main` that change more than docs, on `v*` tags and on manual dispatch; artifacts are kept for 30 days and are available to users with access to the repository. Each tagged [release](https://github.com/trexchery/shiftbar/releases/latest) also carries the Apple Silicon app as `shiftbar-macos-arm64.dmg` and `shiftbar-macos-arm64.zip`, each with a `.sha256` file: open the disk image and drag Shiftbar to Applications, or pass the zip to `install.sh` as above.

Builds are ad hoc signed, not notarized (that needs a Developer ID and Apple credentials), so macOS refuses a downloaded build the first time. Open **System Settings → Privacy & Security**, scroll down and click **Open Anyway**; it asks only once. The installer does not disable Gatekeeper or clear quarantine attributes.

CLIs are found wherever your own terminal finds them (Shiftbar asks your login shell for its `PATH` once, at start), so nvm, bun, volta and Homebrew installs all count.

## Upgrading from Patch Goblins

Quit the old app first (its menu bar, **Quit**); Shiftbar refuses to start while it runs, and says so in an alert. Opening Shiftbar once then moves `~/Library/Application Support/patch-goblins` to `shiftbar` and, if launch at login was on, replaces the old login item with `com.shiftbar.app`. Accounts and logins live in the engine's own store and Keychain entries, which never moved.

## Use

Launch **Shiftbar** from Applications. The menu bar title shows the active account's usage. **A click opens the panel, a right click (or Control-click) the menu.**

**The panel** is the Windows one, drawn natively: the account in use of every CLI, as a bar that fills with what is used of its tightest limit, and every agent window at work, what it runs, for how long, with how many workers, and on which computer. What needs you comes first. It stays open when pinned, and follows the light or dark appearance.

- Every other account is a small tile beside the one in use; a click opens it, and **Switch** moves that CLI to it.
- A click on an agent's window brings its tab to the front in Terminal or iTerm (macOS asks once whether Shiftbar may control that app); in any other terminal the app comes forward. A window inside tmux cannot be told apart, so nothing happens.

It is read from this Mac's own process list and the CLIs' own files, and from the other computers you connected. **Settings › Show what every agent is running** switches the agents off, and the panel lists the accounts alone.

**The menu** lists every account (click one to switch), with **Rotate to next**, **Switch to best**, **Next available**, add, remove, disable and enable, switch history, and the engine's own **Settings** (title, refresh interval, **Auto-switch accounts**).

**Codex, Grok and Antigravity.** Each CLI you have installed (or enrolled an account for) gets its own submenu above **Shiftbar**: its accounts with usage and the plan the CLI reports (a click switches that CLI's login for new sessions; running sessions keep theirs), and **Sign in another … account** (the CLI's own login in a temporary profile, in Terminal, so the login you use now is untouched). With auto-switch on, each CLI moves to another of its accounts near its limit, and work that stops at a limit carries on: a session whose terminal is gone reopens in Terminal on the account with room, conversation resumed; when every account of that CLI is out, the next CLI with room (in the order Claude, Codex, Grok, Antigravity) resumes the whole conversation as its own session (Antigravity starts from notes that carry it). A Claude Code session that stops with every Claude account out carries on the same way, in the next CLI with room. Nothing closes or types into a window that is open.

The **Shiftbar** submenu adds:

- **Open account dashboard**: the engine's interactive dashboard in Terminal.
- **Sign in another account…**: the official Claude Code login in an isolated profile, then the account is added.
- **Prime fresh 5-hour windows** and **Auto-Prime status**: start fresh windows early with one tiny request, now or automatically.
- **Account tools**: for each account, **Open terminal…** (Claude Code as that account, in a folder you pick), **Set alias…**, **Assign folder…** and **Browser profile** (while the browser switch is on: Auto, the profile named after or signed in as the account's email, or one you pick), plus removing and viewing folder mappings.
- **Settings**, in the Windows panel's sections and words: *Accounts & sessions* (**Show what every agent is running**, **Let my agents take turns** ([how](runs.md#taking-turns); it asks before it adds to the CLIs' instruction files), **Other computers**, **Start 5-hour windows early (Auto-Prime)**, **Use a folder's assigned account**, **Restore Remote Control in new terminals**, **Terminal start folder…**), *Notifications* (**Usage limit alerts**), *Browser* (**Open each account's browser profile**, **Browser to use**: Google Chrome, Chrome Canary, Microsoft Edge or Brave, whichever are installed, and **Close the old account's windows**) and *Startup* (**Start at login**: registers a launchd LaunchAgent).

Auto-switch, quota notifications, Auto-Prime and the browser profile switch are off by default. A terminal opened as an account stays on that account through switches; with **Restore Remote Control in new terminals** on, it starts with `--remote-control` when the last session in that folder used it.

**Browser follows the account.** Claude in Chrome only connects when the extension is signed in to the same claude.ai account as Claude Code, so keep one browser profile per account. When the default login changes, Shiftbar opens the new account's profile (`open -na <browser> --args --profile-directory=…`) unless it already has a window. A running Claude session stays tied to the profile it started with, so the old profile's windows close only after every Claude session that started before the switch has ended. Closing goes through System Events and needs **System Settings → Privacy & Security → Accessibility** for Shiftbar; without it the windows stay open and the log says so once. Pending closes survive a restart (`browser_pending.json`) and expire after 7 days.

The backend is started by the app. Its executable only answers:

```bash
"$HOME/Applications/Shiftbar.app/Contents/Resources/backend/shiftbar-backend" --version
"$HOME/Applications/Shiftbar.app/Contents/Resources/backend/shiftbar-backend" --help
```

## State and recovery

Desktop settings, logs and Auto-Prime records live under `~/Library/Application Support/shiftbar`. The engine keeps its store under `~/.claude-swap-backup` and uses the macOS Keychain. Both stay outside Git. `SHIFTBAR_DATA` selects a separate, isolated desktop instance for development or synthetic testing (the old `PATCH_GOBLINS_*` names still work).

The backend takes a private instance lock and runs on a single-thread synchronization context. State writes are atomic. Quitting the app stops the backend; if the backend stops on its own the menu shows "Shiftbar (stopped)" with **Restart backend**, and the app also restarts it a few times by itself.

## Security boundaries

- Account credentials stay in the engine and the macOS Keychain. The protocol between the menu bar and the backend carries account status and requests, never credential exports.
- The menu bar app makes no network calls of its own: usage and logins go through the engine to each CLI's own provider, and to other computers only while you look for one and once you connected it ([how](runs.md#other-computers)). No telemetry, no proxy.
- Logs and diagnostics pass through the shared secret redactor. Tests use synthetic credentials.

## Gaps against the Windows tray

- **Fewer tools for the other CLIs.** Codex, Grok and Antigravity have accounts, usage, switching, sign-in, auto-switch and continuing stopped sessions here, but no folder pins or browser follow (those are Claude Code features). Their notices are plain notifications without buttons: a session whose terminal is still open, or that stopped before Shiftbar started, is told about and never reopened by itself.
- **No Continue button.** The Windows tray reopens a stopped window on an account with room. On macOS, with auto-switch on, a session stopped at its limit raises a "Terminal needs attention" notice when another account has room; the session stays open and you continue it yourself.
- **No pin on a window.** On Windows a Claude window can be kept on its account when the others switch. The macOS panel has no such pin.
- **Remote Control is not reconnected after a switch (Windows only).** A switch of the default login drops Remote Control in running Claude Code windows. On Windows the tray types `/remote-control` into idle ones (`dock/Shiftbar/RemoteControl.cs`, `ConsoleNudge.cs`); macOS has no equivalent yet (it would need the Accessibility API to read and type into Terminal). Type `/remote-control` in each window yourself.
- **Background agents stopped at a limit are not resumed (Windows only).** When a usage limit stops the workflow agents or subagents of a window that already ended its turn, the Windows tray, with auto-switch on, types one line into that idle window once its account has room again, so its work carries on (`dock/Shiftbar/CarryOn.cs`). On macOS, type `resume` in that window yourself.
- **Window names stand only in the panel.** On Windows Shiftbar also puts each short name first on its terminal tab; on macOS a tab's title belongs to the program in it.
- **Exclusive switching is automatic only.** Automatic switches never move the default login onto an account another `cswap run` terminal is holding, because on macOS nothing keeps the two logins in step. A manual switch from the menu to such an account only warns.
- **No consent dialog.** The Windows tray asks you to acknowledge each provider's terms (Anthropic, OpenAI, xAI, Google) the first time you turn on auto-switch; the macOS menu does not. The README's terms note applies all the same.
- **One setting is file-only.** The switch delay (`cswap config`) has no macOS menu entry.
- **Pace lines** (whether a week will last) are in the engine's dashboard, not in the panel.

## Build and verification

```bash
bash macos/build-macos.sh
```

It uses the locked Python dependencies of the menu bar, publishes the backend and compiles the engine for `osx-arm64`, builds the standalone py2app bundle, signs it ad hoc, runs the executable smoke checks and writes `shiftbar-macos-arm64.zip`, `.dmg` and `.sha256` files under `dist/`.

What CI verifies, and what it does not, is in [macos-verification.md](macos-verification.md).
