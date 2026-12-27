<p align="center">
  <img src="assets/readme/hero.png" width="100%" alt="Shiftbar: all your coding agents, one glance. What needs you, the account in use of each CLI, then each computer and the windows working on it, what each one runs, for how long and with how many workers; every other account is a small tile whose two columns show its 5 hours and its week.">
</p>

<p align="center">
  <a href="https://github.com/trexchery/shiftbar/releases/latest/download/shiftbar-win-x64.zip"><img src="https://img.shields.io/badge/Download-Windows%2011-4F5BD5?style=for-the-badge" alt="Download for Windows 11"></a>
  <a href="https://github.com/trexchery/shiftbar/releases/latest/download/shiftbar-macos-arm64.dmg"><img src="https://img.shields.io/badge/Download-Mac%20(Apple%20Silicon)-4F5BD5?style=for-the-badge" alt="Download for a Mac with Apple Silicon"></a>
  <br>
  First time? <a href="#quick-start">Quick start</a> says what to click when Windows or macOS warns.
</p>

<p align="center">
  <a href="https://github.com/trexchery/shiftbar/releases/latest"><img src="https://img.shields.io/github/v/release/trexchery/shiftbar?style=flat-square&color=4F5BD5&label=download" alt="Latest release"></a>
  <img src="https://img.shields.io/badge/Windows%2011-x64-4F5BD5?style=flat-square" alt="Windows 11 x64">
  <a href="docs/macos.md"><img src="https://img.shields.io/badge/macOS-Apple%20Silicon-4F5BD5?style=flat-square" alt="macOS Apple Silicon"></a>
  <a href="LICENSE"><img src="https://img.shields.io/badge/license-MIT-4F5BD5?style=flat-square" alt="MIT license"></a>
  <img src="https://img.shields.io/badge/telemetry-none-4F5BD5?style=flat-square" alt="No telemetry">
</p>

<p align="center">
  <b>See what every agent is doing, and keep going past a limit.</b><br>
  Shiftbar lists your Claude Code, Codex, Grok and Antigravity windows and what each one runs,<br>
  moves you to an account with room before a limit, and when a whole CLI runs dry, carries the conversation into the next one.
</p>

## Why Shiftbar

- **👀 See what every agent is doing.** Each open window by the name on its tab, what it runs, for how long, and which ones are late, stuck or waiting for you. Found on its own, for all four CLIs. ([How it works](docs/runs.md))
- **🔀 Switch without breaking anything.** One click, or automatic near a limit. A switch never closes a window you can see. An account you pick yourself stays until it runs out.
- **🧰 Four CLIs, any plan.** [Claude Code](https://docs.anthropic.com/en/docs/claude-code), [Codex](https://github.com/openai/codex), [Grok](https://x.ai) and [Antigravity](https://antigravity.google) (`agy`), each with its own accounts. Personal, Plus, Team, Enterprise: Shiftbar shows whatever usage the CLI reports for that login.
- **📊 Every limit in one place.** The account in use shows how much of its 5 hours and its week is gone and when each starts anew; every other one is a small tile whose two columns fill the same way.
- **🚦 Let your agents take turns.** Optional: tests and builds started by any of the four CLIs share the processor and wait for each other instead of choking the computer, or run on another of your computers ([how](docs/runs.md#taking-turns)).
- **🔗 Connect any Mac to any PC.** Shiftbar shows the computers on your network; pick yours, compare a six-digit number, done: each shows how busy the other is, and your agents' tests can run on either. Your own network only, encrypted, no accounts and no SSH ([how](docs/runs.md#other-computers)).
- **⏭️ Work carries on at a limit.** A stopped session moves to another account of the same CLI. When every account of that CLI is out, the **whole conversation** moves to the next CLI with room and resumes there.

## How carry-on works

```mermaid
flowchart LR
    A["Session stops<br/>at a usage limit"] --> B{"Another account<br/>of this CLI has room?"}
    B -- yes --> C["Reopen it on<br/>that account"]
    B -- no --> D["Rewrite the conversation as<br/>the next CLI's own session"]
    D --> E["Open it with that CLI's<br/>resume command"]
```

- **Same CLI first.** Claude windows stopped by a limit are told to carry on in place once their login has room again: no second window. Antigravity counts as having room while any model group does, so spent Gemini models hand over to its Claude and GPT models.
- **Then the next CLI**, in the order you set (default: Claude → Codex → Grok → Antigravity). Requests, replies, and earlier tool calls go across as text, with secrets redacted and the oldest turns dropped if it would not fit. On Windows it stays in the same tab: once you're away, Shiftbar exits Claude Code there and starts the next CLI in that tab's shell (a tab with no shell to return to gets a new window).
- **Antigravity** can't take a written session, so it starts from notes that carry the whole conversation. If anything fails, the next CLI starts from short hand-off notes.

## How it compares

|  | Shiftbar | [claude-swap](https://github.com/realiti4/claude-swap) | [Claude Usage Tracker](https://github.com/hamed-elfayome/Claude-Usage-Tracker) |
|---|:---:|:---:|:---:|
| Usage meters for several accounts | ✅ | ✅ | ✅ |
| Switches logins | ✅ Claude, Codex, Grok, Antigravity | Claude | Claude |
| Accounts side by side | ✅ | ✅ | ✅ |
| Auto-switch | ✅ near a limit, all four CLIs | ✅ near a limit | at the limit |
| Moves a stopped conversation to another CLI | ✅ | – | – |
| Native app | ✅ Windows tray, macOS menu bar | CLI | macOS |

Everything stays on your own computers: no proxy, no cloud, no telemetry.

## Quick start

Shiftbar finds the CLIs and logins that are on the computer. If there is none yet, it says where to get one.

1. **Download** from the [latest release](https://github.com/trexchery/shiftbar/releases/latest):
   - **Windows 11:** `shiftbar-win-x64.zip`. Extract it and run `shiftbar.exe`. Windows does not know the publisher yet: click **More info**, then **Run anyway**.
   - **macOS (Apple Silicon):** `shiftbar-macos-arm64.dmg`. Open it, drag Shiftbar to Applications and open it. macOS refuses it the first time: go to **System Settings → Privacy & Security**, scroll down and click **Open Anyway**. See [docs/macos.md](docs/macos.md).
2. **Answer two questions,** asked once, in the panel: whether you want to use another computer too, and whether your agents' big tests should take turns. **No** or **Skip** is fine: **+** and **Settings** have both later. Shiftbar then starts with the computer; the last step says so and has **Turn off**. ([What connecting does](docs/runs.md#other-computers))
3. **Your accounts.** The logins already on the computer are there from the start. To add another, click **+** in the panel and sign in through that CLI's own login.
4. **Work.** Click an account in the panel to open it, then **Switch**, or use **Open terminal** (on a Mac under **Account tools**) to run a CLI as one specific account. Drag accounts and computers into the order you like.
5. **Optional: turn on auto-switch** in the tray menu (on a Mac: **Settings → Auto-switch accounts**). On Windows, choose which CLIs it covers, and their order, under **Settings → Switching → CLIs and fallback order**.

**Updating:** quit Shiftbar (right-click its icon and choose **Exit**; on a Mac choose **Quit** in its menu) and close windows opened as one specific account, then put the new version in the place of the old one. Accounts and settings stay. Before going back to an older version, switch off **Let my agents take turns**: it may not know how to take that out again.

## What's inside

<table>
<tr>
<td width="33%" valign="top">

**Accounts**

- four CLIs, side by side
- meters, weekly pace, next reset
- plan name where the CLI gives one
- one-click switch
- one `/stats` across Claude accounts

</td>
<td width="33%" valign="top">

**Sessions**

- a terminal per account
- folder pins (Claude)
- every agent window and what it runs
- click a window to bring its tab up
- Remote Control reconnect (Claude)
- browser profile follows the account

</td>
<td width="33%" valign="top">

**Limits**

- auto-switch inside each CLI
- a pin that leaves single windows out of switching ([how](docs/runs.md#keeping-one-window-on-its-account))
- whole-conversation carry-on across CLIs
- open Codex sessions follow a switch
- quota alerts
- Auto-Prime (Claude)

</td>
</tr>
</table>

Everything under **Limits** is off until you turn it on.

<details>
<summary><b>Optional setup</b></summary>

**Claude in Chrome.** The extension only connects when it is signed in to the same claude.ai account as Claude Code. Shiftbar can open the right browser profile on every switch:

1. In Chrome, Chrome Canary, Edge or Brave, make a profile per Claude account, named after its email.
2. In each profile, sign in to claude.ai and the Claude extension with that account.
3. In Settings, turn on **Open each account's browser profile** (Browser) and pick **Browser to use**. A profile with another name can be picked in the account's **More** menu (**Account tools** on macOS).

Running sessions keep the profile they started with. Only a switch opens a profile: a window you close stays closed. The old account's windows close once those sessions end; turn off **Close the old account's windows** to keep them.

**Open Codex sessions follow a switch.** Turn on **Move open Codex sessions too** (Settings → Switching; the Codex submenu on macOS). Codex then asks Shiftbar for the active login each turn through a provider added to `~/.codex/config.toml`. Turning it off removes it; a backup stays at `config.toml.shiftbar-backup`.

**Window names.** Every window has a short name of two characters, such as `c0`, that stays as long as its chat does (Antigravity: as long as the window is open). It stands before the window's name in Shiftbar and, on Windows, first in its terminal tab's title (`c0 ✳ Fix the login page`), so you find one by the other. Codex renames its own tab many times a second, so its windows have theirs only in Shiftbar. Turn the tabs off in Settings → Agents.

</details>

<details>
<summary><b>Good to know</b></summary>

- **Local only.** No telemetry, no cloud sync, no proxy. Logins are sealed under `.claude-swap-backup` in your profile (DPAPI on Windows, the Keychain on macOS). Nothing leaves the machine except each CLI's own requests, a check for a new release, and what you send to a computer you connected yourself.
- **Never interrupts.** Shiftbar never closes a window you can see. One thing it does with auto-switch on, once you are away: a Claude window that stopped at its limit, with no other Claude account that has room, is left with `/exit`, and the next CLI carries the work on in that same window. It types into a window only when its prompt is empty and no permission prompt is open. `/remote-control` goes in right after a switch, even while a turn runs or you are at the keyboard (it is the bare command, no title). The one line starting `Shiftbar:` that tells a limit-stopped Claude window to carry on waits for an idle window and for you to be away, once per stop.
- **Windows only, for now:** one-click Continue, keeping a window on its account, the fallback-order list in Settings, Remote Control reconnect, and carrying on in place. macOS has the same panel, with accounts, switching, auto-switch and carry-on for all four CLIs; [docs/macos.md](docs/macos.md) lists the gaps.
- **Antigravity usage** comes from the installed `agy` itself (`agy usage`), which also renews its own sign-ins, so no secret ships with Shiftbar.
- **One `/stats`.** Usage on your other Claude accounts is added to the "All time" view of your normal `claude` after each UTC day. Preview with `cswap stats-sync --dry-run`.
- **Unsigned builds.** Windows and macOS warn on first open; Quick start says what to click. Each download has a `.sha256` file. See [SECURITY.md](SECURITY.md).
- **Upgrading from Patch Goblins:** quit the old tray and run `shiftbar.exe` once. Settings, logins and autostart carry over.
- **The engine is `cswap`.** It is not a command of its own after installing: run it by its full path, `engine\cswap.exe` in Shiftbar's folder or `/Applications/Shiftbar.app/Contents/MacOS/cswap`. See [docs/engine.md](docs/engine.md). `cswap transplant --from claude --to codex --dir <folder>` runs carry-on by hand.
- **Build from source:** `pwsh dock\build.ps1` (needs the .NET 8 SDK and the C++ build tools of Visual Studio). On macOS: `bash macos/install.sh`.
- **Removing Shiftbar.** First turn off **Move open Codex sessions too**, **Let my agents take turns** and **Start at login** in Settings, so that nothing points at it any more. Remove connected computers too. Then quit it and delete its folder (on a Mac: the app). The logins it saved stay in `.claude-swap-backup` in your profile (on a Mac also in the Keychain): `cswap purge` deletes them, before you delete the folder. The logins your CLIs use now stay either way. If you once set `BUN_OPTIONS` for tab names (v0.9.0 and earlier), take it out first, as Claude Code does not start while it names a missing file: `[Environment]::SetEnvironmentVariable('BUN_OPTIONS', $null, 'User')`.

</details>

> [!IMPORTANT]
> **Read each provider's terms.** Anthropic's [Consumer Terms](https://www.anthropic.com/legal/consumer-terms) and [Usage Policy](https://www.anthropic.com/legal/aup), OpenAI's [terms of use](https://openai.com/policies/terms-of-use), xAI's [terms](https://x.ai/legal/terms-of-service) and Google's [terms of service](https://policies.google.com/terms) restrict sharing credentials and automated access, and plan limits assume ordinary individual use. Team and work accounts are also bound by your organisation's rules. Add only accounts that are yours. Auto-switch and Auto-Prime are off by default; turning them on is your call. Shiftbar is not affiliated with Anthropic, OpenAI, xAI or Google.

<p align="center"><sub><a href="LICENSE">MIT</a></sub></p>
