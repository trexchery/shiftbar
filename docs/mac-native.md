# How the Mac app is built

One C# program, `dock/Shiftbar.Mac` (.NET 8, NativeAOT, Apple Silicon): the menu bar item, the panel and what looks after the accounts. The credential engine is a program of its own beside it (`cswap`, dock/Cswap.Cli). `macos/build-macos.sh` makes the bundle.

| Part | Where |
|---|---|
| AppKit through `objc_msgSend`, drawing | `Native/` |
| The panel's window, menus, dialogs, notifications, terminals | `Window/` |
| What the app decides, sign-ins, start at login, carry-over from older versions | `App/` |
| What the panel shows and where | `Layout/` |
| What it shares with the Windows tray, and its reach into Mac terminals | `dock/Shiftbar.Backend`, whose `Shared.props` lists the tray's files |

`dotnet build dock/Shiftbar.Mac` works on any system, without AOT, and dock/Shiftbar.Mac.Tests runs its pure parts there. Only `Native/` and `Window/` call macOS.

## The seams

- **`ILayout`** (`Layout/ILayout.cs`) turns a `PanelState` into `Scene`s. The window asks for nothing else.
- **`PanelState`** (`Layout/State.cs`) is all it may know. Its accounts, windows, runs and setup are the backend's own types (`PanelTypes.cs`).
- **`MacPanel(layout, state, act)`**: `state` is asked before each drawing; `act(what, about)` gets what a click asks for. `Refresh()` after anything changed, `Settings()`, `Refused(about, why)` when something asked for could not be done, `Held` while the setup must stay in sight, `Picking` while a folder dialog is open.
- **`BackendLink`**: `Start()`, `Ask(core => ...)`, `Tell(core => ...)`, `Status()`, `Stop()`. The core runs on a thread of its own; an `await` in the app comes back to the main thread. What it says by itself comes as a `BackendEvent`.
- **`Entry`, `StatusItem.Show(entries)`**: a menu is a list; `null` is a line, `Inside` a submenu, `On` a tick, no `Do` a grey entry.
- **`Dialogs`**: `Alert`, `Ask`, `Folder`. **`Notices.Tell`**: a notification; macOS asks the person at the first one, and gives an app outside a bundle none. **`Terminals.ShowAsync(tty, pid)`** brings a window's tab to the front.

What both panels share is one file, which the Mac project links: `Tones.cs` (colours), `Fly/Measures.cs` (sizes), `Fly/Deck.Places.cs` (the list's end), `Fly/SettingsList.Names.cs`, `Motion.Curves.cs`, `Arrangement.cs`. Put anything more that is plain C# there rather than copying it.

## A scene

The ops are in `Layout/Ops.cs`. Points, y goes down; a colour is a `Tint` out of `Look`. The order of the ops is the order of drawing, and the last `Hit` put somewhere wins; one that is `Unseen` can only be heard. `First`, `Last` and `Below` count ops, so give the same number of them also where one draws nothing (`RectOp.Gone`).

### What a click is about

| `what` | `about` |
|---|---|
| `account`, `tile`, `unfold` | `Whose(Cli, Number)` |
| `sessionterminal`, `sessioncontinue` | `string`, the window's session |
| `allsessions` | `null` |
| `include` | `Include(Cli, Number, On)` |
| `folder`, `unmap` | `FolderOf(Number, Folder)` |
| `profile` | `Picked(Number, Email, Dir)` |
| `set` | `SetTo(Key, Value)`, a bool, an int or a string |
| `order` | `Chip(Cli, On, Rest)` |
| `window`, `continue`, `keep`, `reconnect` | `PanelWindow` |
| `addfolder` | `int`, the account |
| `addhost`, `ask`, `do`, `fold`, `gone`, `machine`, `more`, `part`, `setup`, `sure`, `yes` | `string` |
| `close`, `connect`, `pin`, `plus`, `refresh`, `report-close`, `report-go`, `save`, `settings`, `ssh`, `update` | `null` |

`MacPanel` keeps to itself what only unfolds, asks or moves something (`Shown.Click`). To `act` go, beside `account`, `include`, `folder`, `unmap`, `profile`, `set`, `window`, `update`, `report-go`, `report-close`, `addfolder`, `addhost`, `best`, `connect`, `continue`, `keep`, `plus`, `reconnect`, `refresh`, `sessionterminal`, `sessioncontinue` and `setup`:

| `what` | `about` |
|---|---|
| `open` | `bool`: the panel opened or closed |
| `toptold` | `null`: the foot has said that the list goes back to its top |
| `arranged` | `Arrangement`, after a drag |
| `menu` | `Whose` or `PanelWindow`: a right click |
| `pinned` | `PanelPin`: how the panel is pinned, and where |
| `rename` | `Renamed(Whose, Name)` |
| `terminal`, `signin`, `remove` | `Whose` |
| `unhost` | `string`, the computer |

`plus` is to open the menu of accounts to add: `new Menu(entries).AtMouse()`.

## A newer version, and a report

`Updates.cs` (shared with the tray) asks, downloads, checks and, for a bundle, exchanges the old app and the new one. `App/MacHandover.cs` is the counterpart of `Handover.cs`: the old process starts the new one and waits for the plan of the swap to be taken away (`MacHandover.Up`, once the backend is ready). **Every later version must do that and answer `--version`**, or no older one can be updated to it. A sign-in runs in a process of its own and holds `signin.lock` meanwhile. A report is `PanelState.Problem`: it takes the whole panel (`Layout/Painter.Report.cs`).

A build with `-p:Proof=true` can be pointed at a release in a folder (`Proof/Update.cs`) to try an update between two bundles; `--proof news panel.json.gz FOLDER` draws the line and a report without a window.

## Motion

The Windows panel is the reference; curves and times stand in `Motion.Curves.cs` and `Fly/Measures.cs`, which both link.
`Window/MacPanel.Motion.cs` brings the panel and takes it away (alpha and place of the window; the rows of the accounts alone
through `Arrive`) and lays the shade over what the pointer is on. `Endings` keeps a run that has ended until its line has folded,
`CoreFades` eases the cores and lights each as its worker lands, `Ease` does what unfolds, and `Sky` flies the workers and runs the
stream as layers. All of it is null or off in the recordings. While nothing changes no timer runs at 60 a second.

A screen reader is told what `Scene.Told` says of a hit (name, switch, chosen, unfolded), else the words on it. A notification's
button (`NotifyEvent.Offer`) goes from the backend straight to `Notices.Tell`; one that needs a folder asks the app for it
(`FolderEvent`). While the backend lists the accounts (`ListingEvent`) the refresh button turns (`Spin`), on a timer of its own
that redraws the actions alone and ends when the arrow is upright again. Opening the panel and that button read old readings anew.

## Scrolling and the list's end

With the agents shown the list ends as on Windows: what has no room is edges, and it rests on a whole piece (`Deck`). The
settings, and the accounts alone, are an ordinary list there and here (`Deck.Plain`): the settings fade where they go on, above
and below, and the accounts alone fade at the foot and have a thumb.

How it moves under the fingers is macOS's own, on purpose: momentum, the bounce past an end and the overlay thumb that shows only
while it is used are what people expect of a list on a Mac, so the Windows panel's wheel glide is not copied. What Shiftbar adds
is the same as there: it settles on a whole piece once it is still (agents shown), and glides to what has just unfolded.

## Keys

`Keys` (pure, tested) says what a key does; `Window/MacPanel.Keys.cs` takes `keyDown:` of the panel, draws the rings and brings
what has one into sight. A box that is typed in keeps its keys; Tab leaves it for the next button.

## VoiceOver

Each thing that can be clicked is a button, checkbox or radio button (`Scene.Told` where the words on it do not say it all).
What is only drawn is a `Scene.Reads`: computers and questions as headings, the rest as text. A question that has just opened
(`Read.Asks`) is announced, as the Windows panel raises its live region.

## Changing the layout

- `Painter` draws one scene, `PanelLayout` puts it together, `Plan` says what the agents' part shows.
- `LayoutTests` say what must hold however it is changed. `ParityTests` hold it against `panel.json.gz`, the answers of the Python panel it was ported from: 982 bodies and 132 heads, dark and light, op by op. The recording cannot be made again. What is meant to look different since is named in `Since`; when a change on purpose touches most of it, delete the recording and its tests.
- Numbers become text through `Py` (`F0`, `F1`, `F2`), which rounds halves to even, as the recording has them. `Recorded.Width` says which text was never measured there.
- Sort with `OrderBy` (stable), never `List.Sort`, and compare text with `StringComparer.Ordinal`: the app runs without cultures.
- `Shown.Trouble` has text keys: a setting's name, `"computers"`, or `Shown.Of(whose)`. `Shown.Asking` for a computer is `Shown.Part(host)`.
- LINQ's `Select` is our own here (`dock/Cswap/Lean.cs`): LINQ's made half the app's size.

## Seeing it work

`-p:Proof=true` builds the app with `Proof/`, which clicks through it with made-up events and writes pictures. Set `HOME`, `SHIFTBAR_DATA` and a stand-in `SHIFTBAR_ENGINE` first; never point it at your own.

```bash
dotnet publish dock/Shiftbar.Mac -c Release -r osx-arm64 -p:Proof=true -o out
out/Shiftbar --proof app FOLDER [first] [light]  # the whole app: first start, accounts, Continue, pins, settings, menu
out/Shiftbar --proof play dock/Shiftbar.Mac.Tests/panel.json.gz FOLDER   # the panel alone: unfolds, types, scrolls, drags
out/Shiftbar --proof bench dock/Shiftbar.Mac.Tests/panel.json.gz SECONDS # closed, at rest, unfolding, workers flying
out/Shiftbar --proof film dock/Shiftbar.Mac.Tests/panel.json.gz FOLDER  # pictures of each motion, and what a screen reader is told
out/Shiftbar --proof link                        # the backend, stopped and started again
```

## The controller

`Controller` decides and `MacFront` does: all of macOS is behind `IFront`, the backend behind `IBackend` (`BackendLink`) and the
engine behind `EngineCli`, so the decisions are tested on any computer (`ControllerTests`, `MenubarTests`, `SystemTests`).

- It runs on the main thread and may `await` the backend and the engine freely. Never wait for a task there: the panel stands still.
- One change after another for each of three lines (settings, what waits for the engine's turn, accounts); the panel shows what
  was asked for at once, and `MacPanel.Refused` says why it did not hold, or else a notification does.
- The menu is made when it opens. While the panel is closed the backend is asked nothing: a timer every 3 s looks at
  `~/.claude.json`'s time, rolls the title's weekly figures and starts a stopped backend again (three times).
- Anything new that is written or read as JSON needs its type in `SharedJson` or `PanelJson`, or is read by hand (`JsonDocument`).
  Two types of one name need a `TypeInfoPropertyName`, and an `init` property loses its initial value (`NativeJsonTests`).
- The login item keeps its label and starts `Contents/MacOS/Shiftbar`. Old login items and terminals may still call `--engine`.
- The panel saves its pin and place as the tray does (`Pinned`, `PinnedOnTop`, `PinnedX`, `PinnedY`, `PinnedTo`); y counts down from the
  top of the first screen.
- An update over the Python app of v0.10 and earlier finds its settings, pins, accounts and login item where they were (`SystemTests`,
  `MenubarTests`), and `Contents/MacOS/Shiftbar --engine` still answers for its open terminals.
