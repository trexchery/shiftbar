# What your agents are doing

The panel's main side lists the Claude Code, Codex, Antigravity and Grok windows at work by the name on their tabs, and what each is running. Nothing has to be set up in the CLIs. It works on Windows and macOS; what only Windows has is marked.

- **First** come the windows that need you, then the account in use of each CLI.
- **Each computer** says how busy it is, how many windows work on it, and its memory and disk; under it, its processor's cores in the colours of who has them at work.
- **One bar per window:** how long and with how many workers on its CLI's colour, then its name and what it runs. The line along its foot is how far the command is, by what it usually takes. **+3** lists all of them, each with its own time; the bar is then only their heading.
- **Order:** windows stopped at a limit and windows waiting for you come first, then the runs under their computer (one with a late run first). Windows that run nothing come last.
- **One size:** the panel never grows or shrinks. With many windows the bars draw closer together, and then the list scrolls.
- **Every account** is a click away: click its tile; click it once more for the details. Escape closes them.
- **Click away** and the list goes back to its top. To have it stay where you leave it, turn off **Scroll up when I click away** in the settings; the first time it happens the panel offers that itself.
- **Click a window** to bring its terminal tab up. A right click on a Claude window opens a new terminal in its folder.
- **The strip under a computer's name** is its processor: a lit block is a busy core, in the colour of the CLI using it, or grey when something else is.
- **Pin a Claude window** (the pin beside its name) to leave it out of switching: see below.
- **Late, in amber:** the command is well past what it usually takes.
- **Commands over in under three seconds** never show.

## Keeping one window on its account

Claude Code windows share one login, so they all move when Shiftbar switches it. Click the pin on a window to leave that one out:

- While its account is the one in use, nothing changes.
- When Shiftbar switches away, the pinned window is closed with `/exit` and started again in the same tab on its own account, with the conversation resumed. This waits until its turn is done and nothing of it runs in the background; a turn under way at the switch finishes on the new account.
- At its account's limit it waits for the reset; it is not moved or continued elsewhere.
- On a Mac this closing and starting again works in tmux only, for now ([why](macos.md#typing-into-a-window)); in another terminal the pin only keeps the window from being continued elsewhere.
- Click the pin again to let it follow. It then goes back to the account in use the same way.

A window opened with an account's **Terminal** button stays on that account by itself. Codex windows keep their account unless **Move open Codex sessions too** is on.

## Where it comes from

| What | Read from |
|---|---|
| Claude Code windows and names | `~/.claude/sessions` |
| Codex windows and names | `~/.codex` (its chat index) and the open `codex` processes |
| Antigravity windows and names | `~/.gemini/antigravity-cli` and the open `agy` processes |
| Grok windows | `~/.grok/active_sessions.json` |
| Commands | this computer's process list: the shells each CLI starts |
| Which window a command belongs to | the chat id each CLI puts in the command's environment |

Shiftbar reads these; it never writes to them, attaches to a process or changes one. From a command's environment it asks for a few named variables (the chat id, and the label below) and drops everything else unread. How long commands take is kept in `run-times.json` in Shiftbar's data folder, under a hash of each command, never the command itself.

A command is named by the first of these it has: `CHECK_WHY='Unit tests for the import'` in front of it, the description Claude Code gives it, a comment on its first line, or the command itself.

## Taking turns

Several agents testing at once can bring a computer to a crawl. **Run heavy tests in turn** in Settings (off until you switch it on) has them run heavy commands through `cswap check`. The agents are told where `cswap` is. In your own terminal use its full path, here and below: `engine\cswap.exe` in Shiftbar's folder, or `/Applications/Shiftbar.app/Contents/MacOS/cswap`.

```
CHECK_WHY='Unit tests for the import' cswap check 'npm test'
```

- **Shares.** While you are at the computer, checks together take about two thirds of the processor; five minutes after your last key or click they may take all of it. A command that was never run before gets at most 4 workers. After that Shiftbar knows how many cores it really kept busy and how much there was to do, and shares by that: a big test suite gets more, one that uses a single core counts as one. What other programs use is taken into account too. Each check finds its number of workers in `CHECK_JOBS`; the variables common tools read (`CARGO_BUILD_JOBS`, `OMP_NUM_THREADS`, `GOMAXPROCS`, pytest-xdist's and others) are set to match.
- **Waiting.** First come, first served, when the shares are out or memory runs low; a command known to be short may use a gap that holds nobody up. One known to make good use of many cores waits a few seconds more when it is over sooner that way. None waits longer than ten minutes: it then starts with one worker, unless memory is all but gone.
- **The command** runs in bash in the same folder at low priority; its output and exit code come back unchanged. Stopping the check stops everything it started. It is stopped after an hour (`--timeout MINUTES`).
- **What changes.** Switching on asks first, then adds a marked part to the instructions file of each CLI installed here: `~/.claude/CLAUDE.md`, `~/.codex/AGENTS.md`, `~/.gemini/GEMINI.md`, `~/.grok/AGENTS.md`. The rest of the file is untouched, and switching off takes the part out again.
- **Without the tray.** Checks do not need Shiftbar open and go on through its updates. `cswap check --status` lists them.

The queue is a folder of small files in `~/.shiftbar/checks`: one per check while it runs, and how long commands took and how many cores and how much memory they used, under a hash. It stays on this computer.

## Other computers

Your computers can show each other how busy they are, and checks can run on the one that has room; those show under the computer they run on. Any Mac or PC connects to any other:

1. On the first start, click **Connect** at **Run tests on other computers**. Later it is **+**, then **Another computer**.
2. It lists the Macs and PCs on your network. Yours has **Connect** if Shiftbar is looking there too, else **Set up**, which says what to open on it.
3. Click **Connect** on one of them. Both show a six-digit number. If it is the same, click **Yes** on both.

That is all, and it is done once: they find each other again by themselves, also after a restart, as long as Shiftbar runs on both (to have it run from the start of the computer, turn on **Start with Windows**, on a Mac **Start at login**). No accounts, no SSH, nothing goes through the internet. `cswap machines connect` does the same in a terminal. The number proves that nobody stands between the two; the key they agree on never leaves them. From then on they talk to each other directly and encrypted (TLS), on your own network only. To end it on both, open **Run tests on other computers** in Settings on either and click the cross.

A connected computer can run commands on the other as you, so connect only your own. Windows may ask once whether Shiftbar may use the network: allow private networks. A Mac may ask whether it may find devices on your local network: allow it; if it was refused, the panel says so and **Allow** opens the setting.

**What looking does.** Nothing is looked for before you click **Yes** or **Another computer**, and it ends with the question. Shiftbar then asks the local network who is there, the way printers and file sharing are found (mDNS and WS-Discovery), and shows only names of Macs and PCs. The list is not kept and goes nowhere.

**Without Shiftbar on it.** A Mac or Linux computer you reach with SSH can run checks too: in Settings, open **Run heavy tests in turn** with its arrow, then **Connect over SSH**. It lists those in your SSH settings. It must have Git, and answer to `ssh NAME` without asking for a password. None is contacted before you pick it. From a terminal: `cswap machines add NAME`, `list`, `remove NAME`.

- **What goes.** Tests, linters and type checks (`npm test`, `pytest`, `cargo test` and the like) started with `cswap check` inside a Git project. Builds and everything else stay here.
- **When.** The other would be done first, counting the wait here and the way there; a computer nobody is sitting at is preferred. Until a command has passed there once, a failure there is run again here, in case something is only missing there.
- **What is sent.** The project's files as they are now, without its history. Nothing Git ignores is sent.
- **What never is.** A project with a file that looks private (`.env`, keys, passwords, patient records) stays here whole. So does one with a new file that is not plainly source code (a photo, a scan, a data dump) until Git tracks it, one that hides changes from Git or keeps files outside it (LFS), and any command with a password or token in it. `cswap machines why` says which file; `cswap machines allow FILE` lets that exact file go. An empty file named `.shiftbar-local`, anywhere in a project, keeps the whole project here for good.
- **What comes back.** The output, the exit code, and the files the command changed, except those Git ignores (a coverage report, say). If you edited one of them meanwhile, yours stays and the other is put beside it as `NAME.result`. The names are printed. Files that agents, editors or the system act on by themselves (`.claude`, `.vscode`, `CLAUDE.md`, Git hooks, programs and scripts of Windows) are never taken over.
- **What is left there.** One folder, `~/.shiftbar/remote`, deleted when you remove the computer.

While a project is on its way, its window stands under the computer it goes to, with a light running along its foot and its cores kept for it. When the command begins there, one small square for each worker rises to its core; when it is over they come home. With Windows' "Animation effects" off, or "Reduce motion" on a Mac, nothing moves and the words say the same.

## Reporting runs from somewhere else

A build queue, or a script that watches another computer, can add its runs. Name its command in `settings.json` in Shiftbar's data folder (`%LOCALAPPDATA%\shiftbar`, or `~/Library/Application Support/shiftbar` on a Mac):

```json
"RunFeeds": [["python", "C:\\tools\\my-feed.py"]]
```

Shiftbar keeps it running and reads one JSON report per line. A report replaces the one before it, and is dropped after 30 seconds without a new one:

```json
{"machines": [{"id": "mini", "name": "Mac mini", "up": true, "cpu": 23, "cores": 12, "ramUsed": 1.0e10, "ramTotal": 1.7e10, "diskFree": 3.3e10, "diskTotal": 2.4e11, "note": null}],
 "runs": [{"id": "42", "machine": "mini", "label": "Whole test suite", "start": 1767614000, "estimate": 95, "workers": 4,
           "phase": null, "waiting": false, "cli": "claude", "session": "<chat id>", "window": "Checkout page rework",
           "folder": "shop", "command": "npm test", "pid": 4242}],
 "last": {"text": "Lint · failed in 48s", "ok": false, "at": 1767614050}}
```

Only `id` is needed. Sizes are bytes, times are seconds since 1970, and `machine` is `here` when left out, or `any` for a run whose computer is not chosen yet. `pid` is a process on this computer that belongs to the run: with it, or with `cli` and `session`, the run shows under its own window, once.
