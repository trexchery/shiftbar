# Guide

What the [README](../README.md) leaves out. More on [agent windows, taking turns and other computers](runs.md), [the Mac app](macos.md) and [the engine](engine.md).

- [Your own order](#your-own-order)
- [When work reaches a limit](#when-work-reaches-a-limit)
- [What Shiftbar types, and when](#what-shiftbar-types-and-when)
- [Window names](#window-names)
- [Open Codex sessions follow a switch](#open-codex-sessions-follow-a-switch)
- [Claude in Chrome](#claude-in-chrome)
- [Your logins and your data](#your-logins-and-your-data)
- [Each provider's terms](#each-providers-terms)
- [Windows and Mac](#windows-and-mac)
- [Installing](#installing), [updating](#updating) and [removing](#removing-shiftbar)
- [Report a problem](#report-a-problem)

## Your own order

Drag an app, one of your other accounts or a computer to where you want it. A computer takes everything that runs on it along. The account in use always comes first in its row.

<img src="../assets/readme/drag.webp" width="440" alt="A computer and an app are dragged up, and back again.">

## When work reaches a limit

Turn on **Auto-switch near a limit** in Settings, the gear in the panel. Unfold it to pick which CLIs it covers, and drag them into the order you want. An account you pick yourself stays until it runs out.

- **Same CLI first.** Claude windows stopped by a limit are told to carry on in place once their login has room again: no second window. Antigravity counts as having room while any model group does, so spent Gemini models hand over to its Claude and GPT models.
- **Then the next CLI**, in the order you set (default: Claude → Codex → Grok → Antigravity). Requests, replies, and earlier tool calls go across as text, with secrets redacted and the oldest turns dropped if it would not fit. On Windows it stays in the same tab: once you're away, Shiftbar exits Claude Code there and starts the next CLI in that tab's shell (a tab with no shell to return to gets a new window).
- **Antigravity** can't take a written session, so it starts from notes that carry the whole conversation. If anything fails, the next CLI starts from short hand-off notes.

To leave a single window out of switching, see [keeping one window on its account](runs.md#keeping-one-window-on-its-account-windows).

## What Shiftbar types, and when

Shiftbar never closes a window you can see, and types into one only when its prompt is empty and no permission prompt is open. The times below are Windows'; macOS is more careful about a window you are at ([how](macos.md#typing-into-a-window)).

- **After a switch:** `/remote-control`, at once, even while a turn runs or you are at the keyboard. It is the bare command, with no title.
- **When a Claude window stopped at its limit and there is room again:** one line starting `Shiftbar:` that tells it to carry on. It waits for an idle window and for you to be away, and comes once per stop.
- **When no other Claude account has room,** with auto-switch on and once you are away: `/exit`, and the next CLI carries the work on in that same window.

## Window names

Every window has a short name of two characters, such as `c0`, that stays as long as its chat does (Antigravity: as long as the window is open). It stands before the window's name in Shiftbar and, on Windows, first in its terminal tab's title (`c0 ✳ Fix the login page`), so you find one by the other. Codex redraws its whole title many times a second while it works, so its tab has the short name only at rest. A terminal opened from Shiftbar starts out named after the CLI and the account, then takes the chat's name once it has one. Turn the tabs off in Settings → Agents.

## Open Codex sessions follow a switch

Turn on **Move open Codex windows too** (Settings, under **Auto-switch near a limit**). Codex then asks Shiftbar for the active login each turn through a provider added to `~/.codex/config.toml`. Turning it off removes it; a backup stays at `config.toml.shiftbar-backup`.

## Claude in Chrome

The extension only connects when it is signed in to the same claude.ai account as Claude Code. Shiftbar can open the right browser profile on every switch:

1. In Chrome, Chrome Canary, Edge, Brave, Vivaldi or Chromium, make a profile per Claude account, named after its email.
2. In each profile, sign in to claude.ai and the Claude extension with that account.
3. Turn on **Switch the browser too**: in Settings, or at the first start, which offers it when there are two or more Claude accounts. To use a profile with another name, click the account's row and pick it under **Browser**.

The profile opens minimized (on a Mac: behind your other windows), because the extension needs it, not you.

Shiftbar uses your default browser if it is one of those, else the first of them that is installed, until you pick one under the switch. While an account has no profile, or two that could be it, a line under the switch names it: Shiftbar does not guess. If the browser you picked is uninstalled, it says so and waits for you to pick another.

Firefox and Safari cannot run the extension this way. Opera and Arc are left out: neither documents how to open one of its profiles from outside. In Vivaldi the old account's windows may stay open, as its toolbar is a web page that Shiftbar does not read.

Running sessions keep the profile they started with. Only a switch opens a profile: a window you close stays closed. The old account's windows are minimized at the switch and close once those sessions end; turn off **Close the old account's windows**, right under the switch, to keep them as they are.

## Your logins and your data

No telemetry, no cloud sync, no proxy. Logins are sealed under `.claude-swap-backup` in your profile (DPAPI on Windows, the Keychain on macOS). Nothing leaves the machine except each CLI's own requests, a check for a new release, and what you send to a computer you connected yourself.

- **Antigravity usage** comes from the installed `agy` itself (`agy usage`), which also renews its own sign-ins, so no secret ships with Shiftbar.
- **One `/stats`.** Usage on your other Claude accounts is added to the "All time" view of your normal `claude` after each UTC day. Preview with `cswap stats-sync --dry-run`.
- **Unsigned builds.** See [Installing](#installing) for what Windows and macOS ask on first open. Each download has a `.sha256` file. See [SECURITY.md](../SECURITY.md).

## Each provider's terms

Anthropic's [Consumer Terms](https://www.anthropic.com/legal/consumer-terms) and [Usage Policy](https://www.anthropic.com/legal/aup), OpenAI's [terms of use](https://openai.com/policies/terms-of-use), xAI's [terms](https://x.ai/legal/terms-of-service) and Google's [terms of service](https://policies.google.com/terms) restrict sharing credentials and automated access, and plan limits assume ordinary individual use. Team and work accounts are also bound by your organisation's rules. Add only accounts that are yours. Auto-switch and **Start each 5-hour limit right away** are off by default. Auto-switch moves a CLI to another of your own accounts near a limit; it never shares one or adds one. Turning either on is your call, and so is keeping to those terms.

## Windows and Mac

macOS has the same panel, with accounts, switching, auto-switch and carry-on for all four CLIs. It has the same buttons, one-click Continue and the pin that keeps a window on its account among them. It types into windows in tmux only, for now ([how](macos.md#typing-into-a-window)), so elsewhere you reconnect Remote Control yourself. [docs/macos.md](macos.md#gaps-against-the-windows-tray) lists what else is missing.

## Installing

Windows and macOS ask before the first open because Shiftbar is not code-signed, so they cannot tell who made it.

**Windows 11**

1. Right-click the downloaded zip → **Extract All** → **Extract**.
2. Double-click `shiftbar.exe`. On *Windows protected your PC*, click **More info** → **Run anyway**. Where Smart App Control is on there is no such button, and Windows does not run unsigned apps.
3. Click **Install Shiftbar**. It copies itself to `%LOCALAPPDATA%\Programs\shiftbar` for you alone (no administrator), adds a Start menu entry and lists itself under installed apps. **Just run it here** leaves it where it is and is not asked again in that folder.

For a script: `shiftbar.exe --install --quiet` and `shiftbar.exe --uninstall --quiet` ask nothing, need no administrator and answer 0 when done, with anything worth knowing on the error stream. The first puts its own version in place whatever is there and starts Shiftbar only if it ran; the second always keeps the saved accounts.

**Mac**

1. Drag Shiftbar from the dmg to Applications, open it and click **Done** on the warning.
2. Open **System Settings → Privacy & Security**, scroll down, click **Open Anyway** and confirm with your password or Touch ID.

## Updating

When a new version is out, the gear in the panel gets a dot, the settings begin with **Shiftbar … is out**, and the icon's right-click menu says it too (on a Mac, its menu bar item's); one notice appears for each version. Click **Update**: Shiftbar downloads it, checks it, puts it where the old one was and starts it; a switch or a sign-in that is under way is finished first. Accounts and settings stay, and windows opened as one account keep running. If anything fails, or the new version does not start, the old one comes back and says why; after a power cut in the middle, the next start or the one after it sees to that. Files of your own in Shiftbar's folder stay: one that has the name of a new file of Shiftbar's is kept beside it, its name ending in `.kept`. Where Shiftbar cannot write to its own folder, runs from a source tree or, on a Mac, from the disk image, it offers the download page instead.

Shiftbar asks GitHub once a day. What is checked, and what is not: [SECURITY.md](../SECURITY.md#updates).

**With a download:** extract the new zip, run its `shiftbar.exe` and click **Update Shiftbar**. An older download only opens the newer one that is installed: to go back, run it with `--install --quiet`. On a Mac, or where you run it from its own folder, quit Shiftbar (on a Mac choose **Quit** in its menu; on Windows right-click its icon and choose **Exit**), close windows opened as one specific account and put the new version in the place of the old one. Before going back to an older version, switch off **Run heavy tests in turn**: it may not know how to take that out again.

**From Patch Goblins:** quit the old tray and run `shiftbar.exe` once. Settings, logins and autostart carry over.

## Removing Shiftbar

**Windows:** **Settings → Apps → Installed apps → Shiftbar → Uninstall**, or run `shiftbar.exe --uninstall`. It asks one thing: keep the saved accounts (the default) or delete Shiftbar's copies of them. The logins your CLIs use now stay either way. It then switches off what it set up elsewhere (the note for taking turns, **Move open Codex windows too**, connected computers, **Start with Windows**, an old `BUN_OPTIONS` entry), and removes its program files, settings, logs, Start menu entry and listing. No CLI window is closed; what one opened as one account still uses goes at your next sign-in, and saved accounts are not deleted while one is open. Codex windows opened while **Move open Codex windows too** was on need a restart. `~/.codex/config.toml.shiftbar-backup`, `~/.shiftbar` (what took turns) and files in Shiftbar's folders that are not its own stay. If you never installed it, delete the folder you unzipped afterwards.

**Mac:** first turn off **Move open Codex windows too**, **Run heavy tests in turn** and **Start at login** in Settings, and remove connected computers. Then quit it and delete the app. The logins it saved stay in `.claude-swap-backup` in your home folder and in the Keychain: run `/Applications/Shiftbar.app/Contents/MacOS/cswap purge` first to delete them.

## Report a problem

Right-click the tray icon (on a Mac, the menu bar item) → **Report a problem**. A short text goes to your clipboard and shows in the panel: versions, which CLIs are installed, which settings are on and the end of the log, with e-mail addresses, user and computer names, folders, addresses and anything like a token replaced, and lines it cannot be sure of left out. Nothing is sent. **Open GitHub** opens an empty new issue; read the text, then paste it.

## The engine, and building it yourself

The engine is `cswap`. It is not a command of its own after installing: run it by its full path, `engine\cswap.exe` in Shiftbar's folder or `/Applications/Shiftbar.app/Contents/MacOS/cswap`. See [docs/engine.md](engine.md). `cswap transplant --from claude --to codex --dir <folder>` runs carry-on by hand.

**Build from source:** `pwsh dock\build.ps1` (needs the .NET 8 SDK and the C++ build tools of Visual Studio). On macOS: `bash macos/install.sh`.
