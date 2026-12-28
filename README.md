<p align="center">
  <img src="assets/readme/hero.webp" width="100%" alt="All your coding agents, one glance. The Shiftbar panel: how much of each account is used, then two computers and the agents working on them. A test suite goes to the Mac mini, its six workers light up six cores there, and they fly back when it is done.">
</p>

<p align="center">
  A small panel in your tray or menu bar: what your agents are doing, how much is left<br>
  on every account, and how busy your computers are. Free, open source, no telemetry.
</p>

<p align="center">
  <a href="https://github.com/trexchery/shiftbar/releases/latest/download/shiftbar-win-x64.zip"><img src="assets/readme/windows.png" height="46" alt="Download for Windows 11"></a>&nbsp;&nbsp;
  <a href="https://github.com/trexchery/shiftbar/releases/latest/download/shiftbar-macos-arm64.dmg"><img src="assets/readme/mac.png" height="46" alt="Download for Mac (Apple Silicon)"></a>
</p>

### <img align="right" width="412" src="assets/readme/agents.png" alt="This PC, 31 percent busy: four windows with their names, how long each has been at it and how many workers it uses."> See what every agent is doing

Every open window by its name: what it runs, for how long, and whether it is late or waiting for you. Click one to bring it up.

Each square is a processor core, in the colour of the agent that keeps it busy.

<br clear="both">

### <img align="right" width="412" src="assets/readme/switch.webp" alt="An account at 94 percent is swapped for one at 5 percent with two clicks."> Never stop at a limit

See how much of its 5 hours and its week every account has used. Switch with two clicks, or turn on **Auto-switch** and Shiftbar does it just before the limit. Your windows stay open.

All accounts used up? The **whole conversation** [moves to the next CLI](docs/guide.md#when-work-reaches-a-limit), say from Claude Code to Codex.

<br clear="both">

### <img align="right" width="412" src="assets/readme/connect.webp" alt="The Mac mini on the network is picked, both screens show the same number, and it is connected."> Use all your computers

Your agents can run their tests on any of your computers. To connect two, check that both show the same number; each can then run commands on the other. [Encrypted, and no SSH to set up.](docs/runs.md#other-computers)

Big tests can also [take turns](docs/runs.md#taking-turns), so that five agents do not choke one computer.

<br clear="both">

## Quick start

1. **Download** and open it. Your system asks first, because Shiftbar is not code-signed and it cannot tell who made it ([what that means](SECURITY.md)):
   - **Windows 11:** right-click the zip → **Extract All** → **Extract**, then double-click `shiftbar.exe`. On *Windows protected your PC* click **More info** → **Run anyway**, then **Install Shiftbar** (or **Just run it here**).
   - **Mac:** drag Shiftbar from the dmg to Applications, open it and click **Done** on the warning. In **System Settings → Privacy & Security**, scroll down to **Open Anyway**, click it and confirm.
2. **Look.** The accounts and windows on this computer are already there. Click **+** to add another account, or the **pin** to keep the panel on top.
3. **Choose.** The first start shows what it found and a few switches: auto-switch near a limit, your browser profile with it, tests in turn, other computers, start with your computer. All are off until you turn them on. Press **Done**; they stay in **Settings**.

**Auto-switch** is the first thing in **Settings**, the gear in the panel.

## More

- [Guide](docs/guide.md): what happens at a limit, window names, browser profiles, updating, removing
- [Agents and computers](docs/runs.md): how windows are found, taking turns, connecting
- [Mac app](docs/macos.md) · [Engine and command line](docs/engine.md) · [Security](SECURITY.md) · [MIT license](LICENSE)

> [!IMPORTANT]
> Add only accounts that are yours, and read [each provider's terms](docs/guide.md#each-providers-terms). Shiftbar is not affiliated with Anthropic, OpenAI, xAI or Google.
