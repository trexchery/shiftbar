# The native Mac app

One C# program, `dock/Shiftbar.Mac` (.NET 8, NativeAOT, Apple Silicon), takes the place of the Python menu bar, its panel and the backend process with its .NET runtime. The credential engine stays a program of its own beside it (`cswap`, dock/Cswap.Cli).

Until the switch-over both apps are built: `macos/build-macos.sh` the old one, `macos/build-native.sh` the new one, into `dist/native`.

## What stands and what is to be ported

| Part | Where | State |
|---|---|---|
| AppKit through `objc_msgSend`, drawing | `Native/ObjC.cs`, `NS.cs`, `Draw.cs` | done |
| The window: panel_mac.py | `Window/MacPanel*.cs`, `Views.cs`, `Sky.cs`, `Clock.cs` | done |
| Menu bar item, menus, dialogs, terminals | `Window/Menus.cs`, `Dialogs.cs`, `Terminals.cs` | done, as pieces |
| The backend within the app | `App/BackendLink.cs`, `dock/Shiftbar.Backend/BackendCore.cs` | done |
| panel.py: clicks, moves, drags, the list's end, colours | `Layout/Shown.cs`, `Moves.cs`, `Hold.cs`, `Deck.cs`, `Look.cs`, `Panel.cs` | done, held against Python |
| panel.py: the layout (`body`, `header`, `footer`, `places`, `trips`, `out`, `homing`) | `Layout/PanelLayout.cs`, `Plan.cs`, `Painter*.cs` | done, held against Python |
| **app.py, menubar.py, launch_agent.py** | `App/Controller.cs` | to do; only a frame: accounts, panel, smoke test |

On Windows `dotnet build dock/Shiftbar.Mac` makes the same code without AOT, and dock/Shiftbar.Mac.Tests runs its pure parts there. Only `Native/` and `Window/` call macOS.

## The seams

- **`ILayout`** (`Layout/ILayout.cs`) turns a `PanelState` into `Scene`s. The window asks for nothing else. `Program.Layout()` names the one that is used, `PanelLayout`.
- **`PanelState`** (`Layout/State.cs`) is Python's `panel_state()`. Its accounts, windows, runs and setup are the backend's own types (`PanelTypes.cs`), not JSON.
- **`MacPanel(layout, state, act)`**: `state` is asked before each drawing; `act(what, about)` gets what a click asks for. `Refresh()` after anything changed, `Settings()`, `Refused(about, why)` when something asked for could not be done, `Held` while the setup must stay in sight, `Picking` while a folder dialog is open.
- **`BackendLink`**: `Start()`, `Ask(core => ...)`, `Tell(core => ...)`, `Status()`, `Stop()`. The core runs on a thread of its own; an `await` in the app comes back to the main thread. What it says by itself comes as a `BackendEvent`.
- **`Entry`, `StatusItem.Show(entries)`**: a menu is a list; `null` is a line, `Inside` a submenu, `On` a tick, no `Do` a grey entry.
- **`Dialogs`**: `Alert`, `Ask`, `Folder`, `Notify`. **`Terminals.ShowAsync(tty, pid)`** brings a window's tab to the front.

What both panels share is one file, which the Mac project links: `Tones.cs` (colours), `Fly/Measures.cs` (sizes), `Fly/Deck.Places.cs` (the list's end), `Fly/SettingsList.Names.cs`, `Motion.Curves.cs`, `Arrangement.cs`. Put anything more that is plain C# there rather than copying it. `own` in `Layout/Look.cs` lists the colours that still differ; take one out and it is the Windows one.

## What Python draws, and its C# type

All in `Layout/Ops.cs`. Points, y goes down. A colour is a `Tint` out of `Look`; `None` is `null`. `bold` 0/False, 1/True, 2 is `Heft.Plain`, `Bold`, `Heavy`.

| Python | C# |
|---|---|
| `("rect", x, y, w, h, radius, fill, line)` | `RectOp(X, Y, W, H, R, Fill, Line)`. No `fill`: the edge is 1.5 thick, else 1 |
| `("rect", 0, 0, 0, 0, 0, None, None)` | `RectOp.Gone` |
| `("bar", x, y, w, h, radius, fill, line, parts)` | `BarOp(..., Parts)`. A part `(x, y, w, h, fill[, corner])` is `Part(X, Y, W, H, Fill, Round)` |
| `("dash", x, y, w, h, radius, colour)` | `DashOp` |
| `("line", x, y, x2, y2, width, colour)` | `LineOp` |
| `("text", x, baseline, text, size, bold, colour)` | `TextOp(X, Base, Text, Size, Bold, Colour)` |
| `("fade", x, y, w, h, colour, strong)` | `FadeOp` |
| `("clip", x, y, w, h, radius, ops)` | `ClipOp(..., Inside)` |
| `("icon", x, y, size, name, colour)` | `IconOp`: x and y are its middle, `name` an SF Symbol |
| `hits`: `(x, y, w, h, what, about)` | `Hit`; the last put there wins |
| `parts`: `(key, window, y, first, last)` | `Piece(Key, Window, Y, First, Last)` |
| `pieces[key]`: `(tall, heads, edge, is)` | `PieceIs(Tall, Heads, Edge, Is)` |
| `trips[key]` | `Trip { Leg, Cli, Bar, Cores }` |
| `field`: `(key, x, y, w, h, size, text, hint)` | `Field` |
| `ends` | `Ends` |
| `below`: `(y, ops, hits, parts)` | `Below(Y, Ops, Hits, Parts)` |

The order of the ops is the order of drawing, and `First`/`Last`/`Below` count them: give the same number of ops, also where one draws nothing.

### What a click is about

| `what` | `about` |
|---|---|
| `account`, `tile`, `unfold` | `Whose(Cli, Number)` |
| `include` | `Include(Cli, Number, On)` |
| `folder`, `unmap` | `FolderOf(Number, Folder)` |
| `profile` | `Picked(Number, Email, Dir)` |
| `set` | `SetTo(Key, Value)`, a bool, an int or a string |
| `order` | `Chip(Cli, On, Rest)` |
| `window` | `PanelWindow` |
| `addfolder` | `int`, the account |
| `addhost`, `ask`, `do`, `fold`, `gone`, `keep`, `machine`, `more`, `part`, `setup`, `sure`, `yes` | `string` |
| `close`, `connect`, `pin`, `plus`, `refresh`, `save`, `settings`, `ssh` | `null` |

`MacPanel` keeps to itself what only unfolds, asks or moves something (`Shown.Click`). To `act` go, beside `account`, `include`, `folder`, `unmap`, `profile`, `set`, `window`, `addfolder`, `addhost`, `connect`, `plus`, `refresh` and `setup`:

| `what` | `about` |
|---|---|
| `open` | `bool`: the panel opened or closed |
| `arranged` | `Arrangement`, after a drag |
| `rename` | `Renamed(Whose, Name)` |
| `terminal`, `signin`, `remove` | `Whose` |
| `unhost` | `string`, the computer |

`plus` is to open the menu of accounts to add: `new Menu(entries).AtMouse()`.

## Holding it against Python

```bash
python dock/Shiftbar.Mac.Tests/record.py    # panel.json.gz: only when panel.py has changed on purpose
dotnet test dock/Shiftbar.Mac.Tests
```

`record.py` runs `tests/test_mac_panel*.py`, dark and light, and writes down each state, what was unfolded, the clock, every text width that was asked for and all that panel.py answered. The file is the same byte for byte on any machine. `Recorded.cs` reads it as the C# types; `Recorded.Differs` says where two scenes part, and `ParityTests` compare every body, head, foot, place and trip. `LayoutTests` say what must hold of the layout however it is changed.

`record.py --real`, on a Mac, records all that unfolds frame by frame with the Mac's own fonts into `panel-mac.json.gz`, which is not kept in Git. `-p:Proof=true` builds the app with `Proof/Proof.cs`, which draws or plays such a recording in the real window:

```bash
dotnet publish dock/Shiftbar.Mac -c Release -r osx-arm64 -p:Proof=true -o out
out/Shiftbar --proof draw RECORDING FOLDER N…  # recorded scenes as pictures
out/Shiftbar --proof layout RECORDING FOLDER N…  # laid out here, held against the recording, those drawn
out/Shiftbar --proof play RECORDING FOLDER     # opens, unfolds, types, scrolls, drags, both looks
out/Shiftbar --proof bench RECORDING SECONDS   # closed, at rest, moving
out/Shiftbar --proof link                      # the backend, stopped and started again
```

Set `HOME`, `SHIFTBAR_DATA` and a stand-in `SHIFTBAR_ENGINE` first.

## Changing the layout

- `Painter` draws one scene, `PanelLayout` puts it together, `Plan` says what the agents' part shows. The order of the ops is the order of drawing.
- While panel.py stands, the two answer alike to the last letter. Numbers become text through `Py` (`F0`, `F1`, `F2`): Python rounds halves to even. Ask for widths of the same texts at the same sizes as Python, or `Recorded.Width` says which one is not in the recording.
- Python's `sorted` is stable: use `OrderBy`, never `List.Sort`. Compare text with `StringComparer.Ordinal`; the app runs without cultures.
- `Shown.Trouble` has text keys: a setting's name, `"computers"`, or `Shown.Of(whose)`, which gives `('account', 'claude', 1)` as Python writes it, because the key of the part it is drawn in says that too. `Shown.Asking` for a computer is `Shown.Part(host)`.
- `Ease` keeps its ways by the same names as Python; the tests compare them.
- LINQ's `Select` is our own here (`dock/Cswap/Lean.cs`): LINQ's made half the app's size.

## Porting the controller

- `Controller` runs on the main thread and may `await` the backend and the engine freely. Never wait for a task there: the panel stands still meanwhile.
- `MenuExtension._set`, `_turn`, `_try`, `_said`: one change after another for each setting, the panel shows what was asked for at once, and `MacPanel.Refused` says why it did not hold. `Refused` is false when what it is about is out of sight: then tell it as a notice.
- Anything new that is written or read as JSON needs its type in `SharedJson` (`dock/Shiftbar/JsonTypes.cs`) or `PanelJson`; without it the build warns and the app fails there. Keep the build free of `IL` warnings.
- The login item keeps its label and has to start `Contents/MacOS/Shiftbar`. Old login items and terminals may still call `--engine`, which `Program` hands to `cswap`.
- Still in Python alone: the menu bar title with usage and countdown, the menu (accounts, add, history, title settings, dashboard, prime, rotate, best, Restart backend), adding accounts and signing in through Terminal, folder terminals, computers, start at login, moving over from Patch Goblins, the alert that the old app runs, the login shell's `PATH`.

## The switch-over

1. Both ports pass.
2. `build-native.sh` takes the name `build-macos.sh` and writes to `dist`; `macos/install.sh` and `.github/workflows/macos.yml` then need no other change than the .NET SDK, and no Python packages.
3. Delete `src/shiftbar`, the py2app setup, their tests, and `BackendHost.cs` with the JSON bridge. Keep `panel.json.gz` until the layout is changed on purpose; then the C# tests are its record.
