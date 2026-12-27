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
- [Updating](#updating) and [removing](#removing-shiftbar)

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

Shiftbar never closes a window you can see, and types into one only when its prompt is empty and no permission prompt is open.

- **After a switch:** `/remote-control`, at once, even while a turn runs or you are at the keyboard. It is the bare command, with no title.
- **When a Claude window stopped at its limit and there is room again:** one line starting `Shiftbar:` that tells it to carry on. It waits for an idle window and for you to be away, and comes once per stop.
- **When no other Claude account has room,** with auto-switch on and once you are away: `/exit`, and the next CLI carries the work on in that same window.

## Window names

Every window has a short name of two characters, such as `c0`, that stays as long as its chat does (Antigravity: as long as the window is open). It stands before the window's name in Shiftbar and, on Windows, first in its terminal tab's title (`c0 ✳ Fix the login page`), so you find one by the other. Codex renames its own tab many times a second, so its windows have theirs only in Shiftbar. Turn the tabs off in Settings → Agents.

## Open Codex sessions follow a switch

Turn on **Move open Codex windows too** (Settings, under **Auto-switch near a limit**). Codex then asks Shiftbar for the active login each turn through a provider added to `~/.codex/config.toml`. Turning it off removes it; a backup stays at `config.toml.shiftbar-backup`.

## Claude in Chrome

The extension only connects when it is signed in to the same claude.ai account as Claude Code. Shiftbar can open the right browser profile on every switch:

1. In Chrome, Chrome Canary, Edge or Brave, make a profile per Claude account, named after its email.
2. In each profile, sign in to claude.ai and the Claude extension with that account.
3. In Settings, turn on **Switch the browser too** and pick the browser under it. To use a profile with another name, click the account's row and pick it under **Browser**.

Running sessions keep the profile they started with. Only a switch opens a profile: a window you close stays closed. The old account's windows close once those sessions end; turn off **Close the old account's windows** to keep them.

## Your logins and your data

No telemetry, no cloud sync, no proxy. Logins are sealed under `.claude-swap-backup` in your profile (DPAPI on Windows, the Keychain on macOS). Nothing leaves the machine except each CLI's own requests, a check for a new release, and what you send to a computer you connected yourself.

- **Antigravity usage** comes from the installed `agy` itself (`agy usage`), which also renews its own sign-ins, so no secret ships with Shiftbar.
- **One `/stats`.** Usage on your other Claude accounts is added to the "All time" view of your normal `claude` after each UTC day. Preview with `cswap stats-sync --dry-run`.
- **Unsigned builds.** Windows and macOS warn on first open; [Quick start](../README.md#quick-start) says what to click. Each download has a `.sha256` file. See [SECURITY.md](../SECURITY.md).

## Each provider's terms

Anthropic's [Consumer Terms](https://www.anthropic.com/legal/consumer-terms) and [Usage Policy](https://www.anthropic.com/legal/aup), OpenAI's [terms of use](https://openai.com/policies/terms-of-use), xAI's [terms](https://x.ai/legal/terms-of-service) and Google's [terms of service](https://policies.google.com/terms) restrict sharing credentials and automated access, and plan limits assume ordinary individual use. Team and work accounts are also bound by your organisation's rules. Add only accounts that are yours. Auto-switch and **Start each 5-hour limit right away** are off by default. Auto-switch moves a CLI to another of your own accounts near a limit; it never shares one or adds one. Turning either on is your call, and so is keeping to those terms.

## Windows and Mac

Only on Windows, for now: being told of a new version and updating with a click, one-click Continue, keeping a window on its account, Remote Control reconnect after a switch, and carrying on in place. macOS has the same panel, with accounts, switching, auto-switch and carry-on for all four CLIs; [docs/macos.md](macos.md) lists the gaps.

## Updating

When a new version is out, the gear in the panel gets a dot, the settings begin with **Shiftbar … is out**, and the icon's right-click menu says it too; one notice appears for each version. Click **Update**: Shiftbar downloads it, checks it, puts it where the old one was and starts it; a switch or a sign-in that is under way is finished first. Accounts and settings stay, and windows opened as one account keep running. If anything fails, or the new version does not start, the old one comes back and says why. Files of your own in Shiftbar's folder stay: one that has the name of a new file of Shiftbar's is kept beside it, its name ending in `.kept`. Where Shiftbar cannot write to its own folder, or runs from a source tree, it offers the download page instead.

This needs **Tell me about new versions** on (the default; it asks GitHub once a day). What is checked, and what is not: [SECURITY.md](../SECURITY.md#updates). The Mac app does not do this yet.

**By hand:** quit Shiftbar (right-click its icon and choose **Exit**; on a Mac choose **Quit** in its menu) and close windows opened as one specific account, then put the new version in the place of the old one. Before going back to an older version, switch off **Run heavy tests in turn**: it may not know how to take that out again.

**From Patch Goblins:** quit the old tray and run `shiftbar.exe` once. Settings, logins and autostart carry over.

## Removing Shiftbar

First turn off **Move open Codex windows too**, **Run heavy tests in turn** and **Start with Windows** (on a Mac: **Start at login**) in Settings, so that nothing points at it any more. Remove connected computers too. Then quit it and delete its folder (on a Mac: the app). The logins it saved stay in `.claude-swap-backup` in your profile (on a Mac also in the Keychain): `cswap purge` deletes them, before you delete the folder. The logins your CLIs use now stay either way. If you once set `BUN_OPTIONS` for tab names (v0.9.0 and earlier), take it out first, as Claude Code does not start while it names a missing file: `[Environment]::SetEnvironmentVariable('BUN_OPTIONS', $null, 'User')`.

## The engine, and building it yourself

The engine is `cswap`. It is not a command of its own after installing: run it by its full path, `engine\cswap.exe` in Shiftbar's folder or `/Applications/Shiftbar.app/Contents/MacOS/cswap`. See [docs/engine.md](engine.md). `cswap transplant --from claude --to codex --dir <folder>` runs carry-on by hand.

**Build from source:** `pwsh dock\build.ps1` (needs the .NET 8 SDK and the C++ build tools of Visual Studio). On macOS: `bash macos/install.sh`.
