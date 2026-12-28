# Shiftbar on macOS

Shiftbar for macOS is a menu bar app for Apple Silicon (macOS 12 or later). It is one native C# program, with the cswap engine beside it. What decides on auto-switch, alerts, early limits and stopped windows is the code the Windows tray runs; only the panel, the menu and the reach into terminals are written for the Mac ([how it is built](mac-native.md)).

Claude Code, Codex, Grok or Antigravity (whichever you use) are the only external tools. The app brings all it runs on, about 27 MB.

## Install

From a source checkout on an Apple Silicon Mac:

```bash
bash macos/install.sh
```

The installer needs Apple's command line tools and the .NET 8 SDK (it gets the SDK through Homebrew when it is missing), builds the app, checks the archive checksum and the app signature, and installs `Shiftbar.app` under `~/Applications`. An earlier install is kept under a timestamped name. `SHIFTBAR_INSTALL_DIR` selects another destination.

To install a downloaded CI archive, extract the GitHub Actions artifact so the application zip and its `.sha256` file sit side by side, then run:

```bash
bash macos/install.sh /absolute/path/shiftbar-macos-arm64.zip
```

The [macOS application workflow](https://github.com/trexchery/shiftbar/actions/workflows/macos.yml) uploads the `shiftbar-macos-arm64` artifact (application zip, disk image, checksums) after its build job succeeds. It runs on pull requests to `main` that change more than docs, on `v*` tags and on manual dispatch; artifacts are kept for 30 days and are available to users with access to the repository. Each tagged [release](https://github.com/trexchery/shiftbar/releases/latest) also carries the Apple Silicon app as `shiftbar-macos-arm64.dmg` and `shiftbar-macos-arm64.zip`, each with a `.sha256` file: open the disk image and drag Shiftbar to Applications, or pass the zip to `install.sh` as above.

Builds are ad hoc signed, not notarized (that needs a Developer ID and Apple credentials), so macOS refuses a downloaded build the first time. Open **System Settings → Privacy & Security**, scroll down and click **Open Anyway**; it asks only once. The installer does not disable Gatekeeper or clear quarantine attributes.

CLIs are found wherever your own terminal finds them (Shiftbar asks your login shell for its `PATH` once, at start), so nvm, bun, volta and Homebrew installs all count.

## Updating

A new version is told of as on Windows: a dot on the gear, a line at the top of the settings with **Update**, the same line in the menu, and one notice ([guide](guide.md#updating)). The app and its engine are replaced as one, in the folder the app is in. Where it cannot do that (that folder cannot be written to, it runs from the disk image or before it was moved, or from a source tree) the button is **Download page**. macOS may ask once more for what you had allowed the old version (typing into Terminal, notifications): to it, an ad hoc signed app is a new one.

Quit Shiftbar (its menu, **Quit**), then put the new app in the place of the old one or run `install.sh`, which builds this checkout unless it is given a zip. Accounts, logins and settings stay, also from v0.10 and earlier, whose app was built on Python: they live outside the app. If Shiftbar started at login, the new one does so once it was opened. macOS may ask again whether Shiftbar may control your terminal or send notifications, because an unsigned app is a new one to it with each version.

## Upgrading from Patch Goblins

Quit the old app first (its menu bar, **Quit**); Shiftbar refuses to start while it runs, and says so in an alert. Opening Shiftbar once then moves `~/Library/Application Support/patch-goblins` to `shiftbar` and, if launch at login was on, replaces the old login item with `com.shiftbar.app`. Accounts and logins live in the engine's own store and Keychain entries, which never moved.

## Use

Open **Shiftbar** from Applications: the panel comes up under its menu bar item, the first time with what it found on this Mac and a few switches (**Switch the browser too** among them, with two or more Claude accounts and such a browser installed); press **Done** when they are as you want them. The menu bar title shows the active account's usage. **A click opens the panel, a right click (or Control-click) the menu.** Started at login it only takes its place in the menu bar, unless the panel was pinned.

**The panel** is the Windows one, drawn natively: the account in use of every CLI, as a bar that fills with what is used of its tightest limit, and every agent window at work, what it runs, for how long, with how many workers, and on which computer. What needs you comes first. It follows the light or dark appearance.

- Every other account rests on a line of its own; a click tells it in full, and **Switch** moves that CLI to it.
- A click on the account in use, or a right click on any, unfolds what you can do with it: **Include in auto-switch**, **Terminal** (that CLI as that account, in a folder you pick), **Sign in** and **Remove**, and for Claude also **Folders**, **Browser** (while **Switch the browser too** is on) and **Rename**. Signing in and removing ask first.
- The **+** in the foot signs in another account of any CLI: its own login in a temporary profile, in Terminal, so the login you use now is untouched.
- The **pin** in the foot keeps the panel open; without it, a click elsewhere closes the panel. The first click keeps it over every other window (a line over the pin), the second leaves it on the desktop, where others may cover it, the third puts it away. After a click in another app, the next click on the pin is the first again. Pinned, it can be dragged by any empty place, and the edges of the screen pull it in. At the next login it is there again. Hidden and opened again, it starts unpinned, where you put it.
- **Continue** on a stopped Claude Code window opens a new one in Terminal that carries the conversation on, as your account with room (or in the next CLI with room). The stopped window stays as it is.
- The **pin beside a window's name** keeps that window on its account whatever the others do ([how](runs.md#keeping-one-window-on-its-account)). **Reconnect** stands on a window whose Remote Control a switch dropped and Shiftbar could not bring back.
- A right click on a Claude Code window opens a new terminal in its folder, or pins it.
- A click on an agent's window brings its tab to the front in Terminal or iTerm (macOS asks once whether Shiftbar may control that app); in any other terminal the app comes forward. A click on a window inside tmux does nothing.

It is read from this Mac's own process list and the CLIs' own files, and from the other computers you connected. **Show what every agent runs** in the settings switches the agents off, and the panel lists the accounts alone.

**Settings** open under the accounts, from the gear in the panel's foot. Each acts at once:

- **Auto-switch near a limit**, with the order the CLIs take over from each other (drag to reorder, click to leave one out), **Longest wait**, **Move open Codex windows too** and **Reconnect Remote Control after a switch**. It asks once whether it may move your logins; until you say yes, Codex, Grok and Antigravity stay as they are.
- **Start each 5-hour limit right away**, **Switch the browser too** ([how](guide.md#claude-in-chrome): Google Chrome, Chrome Canary, Microsoft Edge, Brave, Vivaldi or Chromium, your default one until you pick, and **Close the old account's windows**) and **Give folders their own account**.
- **Show what every agent runs**, **Run heavy tests in turn** ([how](runs.md#taking-turns); it asks before it adds to the CLIs' instruction files) and **Run tests on other computers**.
- **Alert me about limits** and **Start at login** (a launchd LaunchAgent).

**The menu**, a right click on the menu bar item, is the Windows tray's: **Open dashboard** (the panel), then **Switch to** and **Add Claude account…** (and one for each other CLI), **Open terminal** and **Project terminals**, the **Auto-switch** tick and, with early 5-hour limits on, **Prime** and **Auto-Prime**, then **Refresh now**, **Settings…**, **Report a problem** and **Quit**. A Mac has in it also **Add from setup-token…**, **Switch history**, **Title in the menu bar** and **Refresh interval**, which the panel cannot do. The engine's own dashboard, with its pace lines, is `cswap tui` in Terminal.

**Keys**, as on Windows: Up and Down move a ring over the accounts where they stand alone and Enter switches to the ringed one; Tab goes over the panel's buttons and Enter or Space press the one it is on; Esc goes back. With **Show what every agent runs** off, the open Claude Code windows are listed under the accounts, stopped ones first, five of them and then **+N more**. The panel is never taller than four fifths of the screen.

**Codex, Grok and Antigravity.** A switch changes that CLI's login for new sessions; running sessions keep theirs. With auto-switch on and your yes, each CLI moves to another of its accounts near its limit, and work that stops at a limit carries on: a session whose terminal is gone reopens in Terminal on the account with room, conversation resumed; when every account of that CLI is out, the next CLI with room, in your order, resumes the whole conversation as its own session (Antigravity starts from notes that carry it). A Claude Code session that stops with every Claude account out carries on the same way, in the next CLI with room. None of this closes or types into a window that is open.

Auto-switch, alerts, early 5-hour limits and the browser switch are off by default. A terminal opened as an account stays on that account through switches, and starts with `--remote-control` when the last session in that folder used it.

### Typing into a window

As on Windows, Shiftbar types two things into an open Claude Code window: `/remote-control` after a switch dropped Remote Control in it, and, with auto-switch on, one line starting `Shiftbar:` once a window stopped at a limit (its own turn, or its background agents) has room again. The rules are the Windows ones: only into an empty prompt, never over a dialog or menu, the carry-on line only when the window is idle and you are away from the keyboard.

It reaches a window by the terminal its process runs in: a **tmux** pane through `tmux` (`send-keys`, `capture-pane`), a **Terminal** or **iTerm** tab through the app's own scripting. No Accessibility permission and no synthetic keys. macOS asks once whether Shiftbar may control the app; if you say no, nothing is typed there, and you can change your mind under **System Settings → Privacy & Security → Automation**.

- Nothing is typed into the tab or pane you are at (in front, with a key or mouse move in the last 30 s), into a tmux pane in copy mode or with synchronized panes. The pin's `/exit` waits for you to leave that window too.
- Nothing is typed unless Claude Code is the program the terminal is with now: not after Ctrl+Z, though its prompt still shows. With Claude Code's vim keys on, only while it shows `-- INSERT --`.
- If macOS's question goes unanswered, Shiftbar asks again after an hour at the earliest, or when you click something that needs it.
- Terminal.app can only type with Return attached. It gets text only into a window with no turn or background work going, and only if its screen is still the one just read; if Claude Code keeps the line in its box, Return follows once it reads exactly so.
- Grey suggestion text in an empty prompt is recognised as empty in tmux. Terminal and iTerm do not say what is grey, so there such a window waits.

Reconnecting is on by default, as on Windows. If macOS or the terminal does not let Shiftbar in, you are told and type it yourself.

To see whether a window can be read (it prints the shape of its prompt, never its text):

```bash
"$HOME/Applications/Shiftbar.app/Contents/MacOS/Shiftbar" rc-nudge --probe <pid of claude>
```

The pin reopens a window on its account as on Windows: `/exit`, then the command at the shell's prompt. A prompt is known only when it ends in `%`, `$`, `#`, `>` or `❯`; with another, or when a script started Claude Code and goes on after it, the conversation opens in a new Terminal window instead.

**Browser follows the account.** Claude in Chrome only connects when the extension is signed in to the same claude.ai account as Claude Code, so keep one browser profile per account. When the default login changes, Shiftbar opens the new account's profile (`open -na <browser> --args --profile-directory=…`) unless it already has a window. A running Claude session stays tied to the profile it started with, so the old profile's windows close only after every Claude session that started before the switch has ended. Closing goes through System Events and needs **System Settings → Privacy & Security → Accessibility** for Shiftbar; without it the windows stay open and the log says so once. Pending closes survive a restart (`browser_pending.json`) and expire after 7 days.

**Notifications** are macOS's own. It asks once, at the first one, whether Shiftbar may send them; change it under **System Settings → Notifications**. A click on one opens the panel.

## State and recovery

Desktop settings, logs and Auto-Prime records live under `~/Library/Application Support/shiftbar`. The engine keeps its store under `~/.claude-swap-backup` and uses the macOS Keychain. Both stay outside Git. `SHIFTBAR_DATA` selects a separate, isolated desktop instance for development or synthetic testing (the old `PATCH_GOBLINS_*` names still work).

One copy runs at a time: opening Shiftbar again shows the panel of the one that runs. State writes are atomic. What looks after the accounts runs on a thread of its own within the app; if it stops, the panel says "Paused", the app starts it again a few times by itself, and the menu offers **Restart backend**.

## Security boundaries

- Account credentials stay in the engine and the macOS Keychain. The app asks the engine for account status and switches, never for a credential.
- The menu bar app makes no network calls of its own: usage and logins go through the engine to each CLI's own provider, and to other computers only while you look for one and once you connected it ([how](runs.md#other-computers)). No telemetry, no proxy.
- Logs and diagnostics pass through the shared secret redactor. Tests use synthetic credentials.

## Gaps against the Windows tray

- **Fewer tools for the other CLIs.** Codex, Grok and Antigravity have accounts, usage, switching, sign-in, auto-switch and continuing stopped sessions here, but no folder pins or browser follow (those are Claude Code features). A session whose terminal is still open, or that stopped before Shiftbar started, is told about, with a button where one answers it, and never reopened by itself.
- **Typing works in tmux only, for now** (see [Typing into a window](#typing-into-a-window)). Terminal and iTerm are built but switched off until they have been tried with real windows (`SHIFTBAR_TYPE_IN_TERMINAL=1` tries them). Elsewhere, `screen` included, Shiftbar types nothing: type `/remote-control` or `resume` there yourself, and the pin only keeps Shiftbar from moving that window.
- **Window names stand only in the panel.** On Windows Shiftbar also puts each short name first on its terminal tab; on macOS a tab's title belongs to the program in it.
- **Exclusive switching is automatic only.** Automatic switches never move the default login onto an account another `cswap run` terminal is holding, because on macOS nothing keeps the two logins in step. A manual switch to such an account only warns.
- **Pace lines** (whether a week will last) are in the engine's dashboard, not in the panel.

## Build and verification

```bash
bash macos/build-macos.sh
```

It needs the .NET 8 SDK and Apple's command line tools. It compiles the app and the engine for `osx-arm64`, puts the bundle together, signs it ad hoc, starts it once under an empty home (`macos/smoke.sh`) and writes `shiftbar-macos-arm64.zip`, `.dmg` and `.sha256` files under `dist/`.

What CI verifies, and what it does not, is in [macos-verification.md](macos-verification.md).
