<p align="center">
  <img src="assets/readme/hero.png" width="100%" alt="Shiftbar: the tray flyout lists your accounts for Claude Code, Codex, Grok and Antigravity with usage meters and the open Claude Code sessions; a toast offers to continue a session that stopped at its limit on another account.">
</p>

<p align="center">
  <a href="https://github.com/trexchery/shiftbar/releases/latest"><img src="https://img.shields.io/github/v/release/trexchery/shiftbar?style=flat-square&color=4F5BD5&label=download" alt="Latest release"></a>
  <img src="https://img.shields.io/badge/Windows%2011-x64-4F5BD5?style=flat-square" alt="Windows 11 x64">
  <a href="docs/macos.md"><img src="https://img.shields.io/badge/macOS-Apple%20Silicon-4F5BD5?style=flat-square" alt="macOS Apple Silicon"></a>
  <a href="LICENSE"><img src="https://img.shields.io/badge/license-MIT-4F5BD5?style=flat-square" alt="MIT license"></a>
  <img src="https://img.shields.io/badge/telemetry-none-4F5BD5?style=flat-square" alt="No telemetry">
</p>

<p align="center">
  <b>Stop rationing your week.</b> When one AI coding account hits its limit, the others sit idle.<br>
  Shiftbar keeps your Claude Code, Codex, Grok and Antigravity accounts in the tray and moves you to the one with room, without closing a session.
</p>

<p align="center">
  <img src="assets/readme/flyout.png" width="300" alt="The flyout: two accounts with 5-hour and weekly meters and a weekly pace line, and a Sessions list where one session stopped at its limit offers Continue on personal.">
  &nbsp;&nbsp;
  <img src="assets/readme/toast.png" width="420" alt="A toast: work stopped at work's limit, with a Continue on personal button.">
</p>

## Why Shiftbar

- **🔀 Switch without breaking anything.** One click, or auto-switch near a limit; an account you pick yourself stays until it runs out. A switch never closes or restarts a window you can see, and on Windows Remote Control reconnects in idle Claude Code windows afterwards.
- **🧰 Four CLIs, any plan.** [Claude Code](https://docs.anthropic.com/en/docs/claude-code), [Codex](https://github.com/openai/codex), [Grok](https://x.ai) and [Antigravity](https://antigravity.google) (`agy`) each get their own accounts section. Personal or paid, whatever plan the login has, Shiftbar shows the usage that CLI reports for it, and the plan name where the CLI gives one.
- **📊 Every limit in one place.** Usage meters for each account, a pace forecast, the next reset, and one count of how many accounts have room across all four.
- **⏭️ Carry on at a limit.** When a session stops at its limit, Shiftbar reopens it on another account of the same CLI. Open Codex sessions can follow a switch too: turn on **Move open Codex sessions too** (Settings, Switching on Windows; the Codex submenu on macOS) and Codex asks Shiftbar for the active login every turn, through a provider Shiftbar adds to `~/.codex/config.toml` (turning it off takes it out again; a backup is kept as `config.toml.shiftbar-backup`). The token never leaves this PC except in Codex's own requests, and Codex extras tied to its own login may be missing while it is on. Antigravity counts as having room while any of its model groups does: when its Gemini models are spent, work starts on its Claude and GPT models. When every account of that CLI is out, it continues the work in the next CLI with room, in the order you set (default: Claude, Codex, Grok, Antigravity). The whole conversation goes with it: Shiftbar rewrites it as a session of that CLI (requests, replies, and the earlier tool calls and results as text, secrets redacted, the oldest turns dropped if it would not fit) and opens it with that CLI's own resume command, so it simply continues. Antigravity, whose conversations Shiftbar can't write, starts from notes that carry the whole conversation; if anything fails, the next CLI starts from short hand-off notes. With auto-switch on, a Claude Code window the limit stopped (its own turn, or background agents it was waiting for) is told to carry on in that same window once the login it reads has room again: no second window. Windows.
- **🪟 Accounts side by side.** Open a terminal as any account while the others keep running. Pin a project folder to a Claude account.

## How it compares

|  | Shiftbar | [claude-swap](https://github.com/realiti4/claude-swap) | [Claude Usage Tracker](https://github.com/hamed-elfayome/Claude-Usage-Tracker) |
|---|:---:|:---:|:---:|
| Usage meters for several accounts | ✅ | ✅ | ✅ |
| Switches logins | ✅ Claude, Codex, Grok, Antigravity | Claude | Claude |
| Accounts side by side | ✅ | ✅ | ✅ |
| Auto-switch | ✅ near a limit, across all four | ✅ near a limit | at the limit |
| Continues a stopped session in another CLI | ✅ | – | – |
| Native Windows | ✅ tray | CLI | – |

Shiftbar is built on claude-swap's credential and usage engine. Everything stays local: no proxy, no cloud.

## Quick start

**Windows 11:** needs at least one of the CLIs installed: Claude Code, Codex, Grok or Antigravity. Shiftbar lists the ones it finds.

1. **Download** `shiftbar-win-x64.zip` from the [latest release](https://github.com/trexchery/shiftbar/releases/latest), extract it, and run `shiftbar.exe`.
2. **Add your accounts.** Open the tray icon and use **+**, pick the CLI, and sign in through that CLI's own official login. The login already on this machine is kept as an account too. Repeat for each account, on any plan.
3. **Work.** Switch from the flyout, or use **Open terminal** to run a CLI as a specific account.
4. **Optional: turn on auto-switch** in the tray menu. It moves each CLI to another of its accounts near a limit, and carries a stopped session on in the next CLI with room. Pick which CLIs it covers, and their order, under **CLIs and fallback order** in Settings (Switching).

**macOS (Apple Silicon):** download `shiftbar-macos-arm64.dmg` from the [latest release](https://github.com/trexchery/shiftbar/releases/latest), open it and drag Shiftbar to Applications. The menu bar app covers all four CLIs; see [docs/macos.md](docs/macos.md) for installing and for what is Windows-only.

**Claude in Chrome (optional):** the extension only connects when it is signed in to the same claude.ai account as Claude Code. Shiftbar can open the right browser profile on every switch:

1. **One profile per account.** In Chrome, Chrome Canary, Edge or Brave, make a profile for each Claude account and name it after that account's email. A profile signed in to Google with the same email also matches.
2. **Sign in.** In each profile, sign in to claude.ai and to the Claude extension with that account.
3. **Turn it on.** In Shiftbar's settings, turn on **Open each account's browser profile** (the Browser section) and pick **Browser to use**. To use a profile with another name, pick it under **Browser profile** in the account's **More** menu (on macOS, under **Account tools**).

**Tab tags (optional, Windows):** to start each Claude Code tab title with the window's short name (`drill-desk-74` → `74 ✳ Fix the login page`), set a user environment variable and open new Claude Code windows:

```powershell
[Environment]::SetEnvironmentVariable('BUN_OPTIONS', '--preload ' + "$env:LOCALAPPDATA\Programs\shiftbar\tabtag.js".Replace('\', '/'), 'User')
```

Point it at the `tabtag.js` beside `shiftbar.exe`, and use a folder path with no spaces. Claude Code will not start while the file it points to is missing, so remove the variable before you move or delete Shiftbar.

## What's inside

<table>
<tr>
<td width="33%" valign="top">

**Accounts**

- Claude Code, Codex, Grok and Antigravity side by side
- usage meters, weekly pace, next reset
- plan shown where the CLI reports it
- one-click switch (best account for Claude)
- one `/stats` for Claude accounts

</td>
<td width="33%" valign="top">

**Sessions**

- terminal per account
- folder pins (Claude)
- live Sessions panel (Claude, Windows)
- Remote Control reconnect (Claude, Windows)
- browser profile follows the account (Claude, opt-in)

</td>
<td width="33%" valign="top">

**Limits**

- auto-switch inside each CLI (opt-in)
- carries a stopped session on, across CLIs (Windows)
- quota alerts for all four (opt-in)
- Auto-Prime (Claude, opt-in)

</td>
</tr>
</table>

> [!IMPORTANT]
> **Read each provider's terms.** Anthropic's [Consumer Terms](https://www.anthropic.com/legal/consumer-terms) and [Usage Policy](https://www.anthropic.com/legal/aup), OpenAI's [terms of use](https://openai.com/policies/terms-of-use), xAI's [terms](https://x.ai/legal/terms-of-service) and Google's [terms of service](https://policies.google.com/terms) restrict sharing credentials and automated access, and plan limits assume ordinary individual use. Team and work accounts are also bound by your organisation's rules. Add only accounts that are yours. Auto-switch and Auto-Prime are off by default; turning them on is your call. Shiftbar is not affiliated with Anthropic, OpenAI, xAI or Google.

<details>
<summary><b>Good to know</b></summary>

- **Local only.** No telemetry, no cloud sync, no proxy. Logins stay on your machine: DPAPI on Windows, the Keychain on macOS.
- **Never interrupts.** Shiftbar doesn't close or restart a CLI window you can see. With auto-switch on, a session whose terminal has already died is reopened with that CLI's own resume command (Windows). A stopped session whose window is still open gets a notification offering to reopen it instead. It types two things only, each into an idle window with an empty prompt while you're away from the keyboard: `/remote-control` after a switch, and, with auto-switch on, one line that starts with `Shiftbar:` and tells a window to carry on. That line goes to a window a usage limit stopped, either its own turn or background agents it was waiting for (a workflow's agents, or subagents): once per stop, when the account the window runs on has room again (after a switch, or a few minutes after the limit has reset), and never when the window has moved on or someone has typed in it since.
- **Windows only, for now:** the Sessions panel, one-click Continue on, the fallback order list in Settings, Remote Control reconnect, and carrying on in place after a limit stopped a Claude Code window or its background agents. macOS has the accounts, switching, auto-switch and automatic carrying-on for all four CLIs in its menu bar; [docs/macos.md](docs/macos.md) lists the gaps.
- **Where each CLI's accounts live.** Each account's login is stored sealed under `.claude-swap-backup` in your profile (DPAPI on Windows), next to Claude's. Nothing is sent anywhere except the CLI's own usage requests. Antigravity's sign-in is refreshed with the OAuth client the installed `agy` itself carries, so no secret ships with Shiftbar. What a CLI shows depends on what its provider reports for the plan, so one plan may show fewer meters than another.
- **Browser follows the account (opt-in).** Chromium browsers only: Chrome, Chrome Canary, Edge and Brave. On every switch, including one made with `cswap`, Shiftbar opens the new account's profile unless it is already open. A running Claude session stays tied to the profile it started with, so the old account's windows close only once every session that started before the switch has ended. Turn off **Close the old account's windows** to keep them. The current account's profile is never closed. On macOS, closing windows needs Accessibility permission (System Settings → Privacy & Security → Accessibility); without it they stay open.
- **One `/stats`.** Usage on your other accounts is added to the "All time" view of your normal `claude` once each UTC day ends. Preview with `cswap stats-sync --dry-run`.
- **Unsigned releases**, so SmartScreen may warn. A `.sha256` checksum ships with every download. See [SECURITY.md](SECURITY.md).
- **Upgrading from Patch Goblins:** quit the old tray and run `shiftbar.exe` once. Settings, logins and autostart carry over.
- **The engine is `cswap`.** It ships in `engine\` and is documented in [docs/claude-swap.md](docs/claude-swap.md).
- **Build from source:** `pwsh dock\build.ps1` (needs [uv](https://docs.astral.sh/uv/) and the .NET 8 SDK). On macOS: `bash macos/install.sh`.

</details>

<p align="center"><sub>Built on <a href="https://github.com/realiti4/claude-swap">claude-swap</a> by Onur Cetinkol · <a href="LICENSE">MIT</a></sub></p>
