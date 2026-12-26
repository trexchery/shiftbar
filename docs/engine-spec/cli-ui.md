# Spec: command line, menu bar, launchd agent, TUI, console output

Area: src/claude_swap cli, printer, appearance, update_check, launch_agent, menubar, tui/*, __init__, __main__.
Written from the dirty side. It states observable behavior and the names/signatures other code binds to. How to build each
piece is the clean-room author's call. All of this must work on Windows and macOS only.

Legend used below:
- TRAY = called by the C# tray (dock/Shiftbar/*.cs, dock/Shiftbar.Backend/*.cs; both go through one class, Engine.cs).
- MAC = called by src/claude_swap/shiftbar_mac.py or macos/*.py.
- OURS = called by an "ours" module or test (handoff, transplant, stats_merge, providers, test_shiftbar_mac*, test_stats_merge...).
- DOC = only documented for people (README, docs/engine.md, `--help`).

---------------------------------------------------------------------------------------------------------------------------
## 1. Process contract (read this first)

### 1.1 Entry points
- Console scripts: `cswap` and `claude-swap` -> `claude_swap.cli:main`; `shiftbar` -> `claude_swap.shiftbar_mac:main`.
  `python -m claude_swap` runs `cli.main`. `python -m claude_swap.goblins` runs `shiftbar_mac.main` (old login items).
- `cli.main()` takes NO arguments and reads `sys.argv[1:]` itself. Tests and MAC rely on this: MAC sets
  `sys.argv = ["cswap", *args]` then calls `cli.main()`; test_shiftbar_mac patches `claude_swap.cli.main` and asserts it is
  called with no arguments; test_stats_merge sets `sys.argv` and calls `cli.main()` expecting a `SystemExit`.
- `main()` ends the process with `sys.exit(code)` for every command that has a meaningful code; a plain success simply returns
  (exit 0). Test-friendly: nothing may call `os._exit`.
- The frozen engines (PyInstaller `cswap.exe` for Windows, py2app `cswap` for macOS; `sys.frozen` is set) are the same code.
  `--version` must work there. `__version__` currently comes from package metadata, which is fragile in a frozen build:
  prefer a constant in `__init__` kept equal to pyproject (smoke checks `cswap --version` and `Shiftbar --engine --version`
  exit 0 and print one line).
- `__init__` exports `ClaudeAccountSwitcher` and `__version__` (other code does `from claude_swap import __version__`).

### 1.2 How the tray runs the engine (TRAY)
The tray starts the engine as a child process with: stdin closed immediately (so no interactive prompt can ever block; input
is piped only when the tray passes some), stdout and stderr captured as UTF-8, `NO_COLOR=1`, `PYTHONUTF8=1`,
`NoDefaultCurrentDirectoryInExePath=1`, working directory = user profile. Default timeout 120 s (auto tick 360 s,
stats-sync 30 min, import-usage 30 s). Consequences for the new CLI:
1. Everything the tray calls must work with no TTY and no stdin; a prompt that gets EOF must fail cleanly, not hang.
2. On non-zero exit the tray shows the LAST non-empty stderr line (else the last stdout line, secrets redacted). So the final
   stderr line of a failure should be the human reason. JSON error envelopes go to stdout and the tray reads them first.
3. stdout must be pure JSON when `--json` is passed (the tray parses all of stdout). No update notice, no theme probe, no
   color, no progress text on stdout in that mode.
4. Exit codes matter only for `auto --once` (see 2.8) and zero/non-zero everywhere else.

### 1.3 Global behavior shared by every command
- Errors: any engine error (type `ClaudeSwitchError`) -> one line `Error: <message>` in red on STDERR, exit 1. In JSON mode
  (`--json` where the command has it) the same error is instead printed on STDOUT as the standard error envelope (field
  `schemaVersion` 1 plus an `error` object; shape owned by json_output) and the exit is 1; nothing on stderr.
- Ctrl-C: dim line `Operation cancelled` (stdout; stderr in JSON mode), exit 130. `auto` says `Auto-switch stopped`;
  `upgrade` says `Upgrade cancelled`.
- Usage errors (bad flag combination) are argparse-style: usage text plus `<prog>: error: <message>` on stderr, exit 2.
- `--debug` exists on every command and turns on debug logging inside the switcher (`ClaudeAccountSwitcher(debug=True)`).
- Root refusal (POSIX only): when the effective uid is 0, every account command except `upgrade`, the provider subtrees,
  `handoff`, `transplant`, `stats-sync` prints `Error: Do not run this script as root (unless running in a container)` and
  exits 1. With Linux dropped, the container exemption can go; keep the macOS root refusal.
- Program name in usage/help is the bare command the user typed (`cswap`, `claude-swap`), stripped of directory and of
  `.exe/.py/.pyw`; falls back to `cswap` for `__main__`, `python`, `python3`, `py` or empty.
- On Windows set the environment flag `NoDefaultCurrentDirectoryInExePath=1` (default only) before anything runs, so a
  `claude` planted in the working directory is never picked up. Force stdout/stderr to UTF-8 with replacement errors so the
  glyphs used in output never crash a legacy console.
- Best-effort native TLS trust: try `truststore.inject_into_ssl()`, ignore any failure. Reason: Windows' stale duplicate
  intermediate certificates break the token refresh of idle accounts under plain OpenSSL. Keep (tiny) unless the HTTP layer
  elsewhere already uses the OS verifier.

---------------------------------------------------------------------------------------------------------------------------
## 2. Command surface

### 2.1 Dispatch order (first match wins; matters because later parsers cannot see these tokens)
Only `argv[0]` is examined; a command must be the first token (`cswap --debug run 2` is NOT supported, `cswap run 2 --debug` is).
1. `codex`, `grok`, `agy` -> hand the rest of argv to the provider engine and exit with its return code. `agy` maps to the
   module `providers.antigravity`; the others map to `providers.<name>`. The call is `providers._auto.main(<module>, rest)`
   which adds `auto`, `enable`, `disable` on top of each engine's own commands. (OURS, TRAY.) Happens BEFORE any theme probe.
2. `handoff` -> `handoff.main(rest)`; `transplant` -> `transplant.main(rest)`; `stats-sync` -> `stats_merge.main(rest)`.
   Each returns an int exit code and the CLI exits with it. (OURS; handoff/transplant/stats-sync TRAY.)
3. Theme setup (cosmetic, any failure ignored): decide the palette from `ui.theme` (see section 6). No probe when colors are
   off, when argv[0] is `run`, or when `--json` appears anywhere.
4. Own-parser commands, checked in this order: `run`, `auto`, `config` (tested against the raw `sys.argv[1]`), `map`,
   `enroll`, `unmap`, `unclaimed`, `alias`, `swap`, `move`.
5. Bare `cswap` (no arguments) with BOTH stdin and stdout attached to a terminal -> behave as `tui`. With either one piped,
   fall through to the "no command given" usage error (scripts must keep getting an error).
6. Memorable verbs on the main parser (table below). A bare verb is rewritten into the single action it names; everything
   after the verb passes through unchanged, so global flags combine with it.
7. Post-run update notice (section 7).

### 2.2 Main-parser verbs
| Verb (aliases) | Positional | Flags that apply | Notes |
|---|---|---|---|
| `help` | none | | prints the full help, exit 0 (also `--help`, `-h`) |
| `list` (`ls`) | none | `--json`, `--token-status`, `--refresh` | TRAY (`list --json [--refresh]`) |
| `status` | none | `--json` | TRAY (`status --json`, reads `active.managed`) |
| `switch` | none = rotate; `NUM\|EMAIL\|ALIAS` = go to that account | rotate: `--strategy {best,next-available}`, `--model NAMES`, `--json`; target: `--json`, `--force`, `--exclusive`, `--auto`, `--protect-live-default` | TRAY (`switch N --json [--auto] [--exclusive]`, `switch --strategy best --json`) |
| `add` | none | `--slot NUM`, `--alias NAME` | TRAY (`add`, first run only) |
| `add-token` | optional `TOKEN` or `-` (stdin) | `--email EMAIL`, `--slot NUM` | DOC; bare = engine asks/reads |
| `remove` (`rm`) | `NUM\|EMAIL\|ALIAS` | | TRAY (`remove N`, stdin `y` + newline). Engine asks for confirmation unless told otherwise; the tray feeds `y`. |
| `disable` / `enable` | `NUM\|EMAIL\|ALIAS` | | TRAY (`disable N`, `enable N`) |
| `export` | `PATH` | `--account NUM\|EMAIL`, `--full` | DOC |
| `import` | `PATH` | `--force` | DOC |
| `import-usage` | `PATH` or `-` | `--hold SECONDS` | TRAY (`import-usage -`, JSON on stdin from another machine) |
| `purge` | none | | DOC; deletes all engine data (no update notice afterwards) |
| `upgrade` (`update`) | none | | see section 7 |
| `tui` | none | | opens the dashboard (section 5); DOC |
| `watch` | none | | dashboard opened on the live monitor view; DOC |
| `menubar` | none | `--install-service`, `--uninstall-service`, `--service-status` | macOS only (section 4); DOC |

Option meaning and validation (each violation is a usage error, exit 2, with the quoted gist):
- No command at all -> "no command given - try '<prog> help'".
- `--token-status` only with `list`; `--json` only with `list`, `status`, `switch`; `--json` and `--token-status` cannot combine.
- `--strategy` only with bare `switch`; `--model` only together with `--strategy` (it makes usage-aware strategies also count
  those per-model weekly limits; `all` means every per-model window; without `--model` the `autoswitch.model` setting is used and
  the result says so).
- `--slot` only with `add`/`add-token`; `--email` only with `add-token`; `--alias` only with `add`; `--account`/`--full` only with
  `export`; `--force` only with `import` or `switch <target>`; `--hold` only with `import-usage`, must be a finite number >= 0
  (0 lifts an earlier hold).
- `--install-service`, `--uninstall-service`, `--service-status` only with `menubar`.
- `--version` prints `<prog> <version>` and exits 0.
- `--refresh` (with `list`): re-read usage for accounts whose reading is older than the 3-minute floor, ignoring the idle
  back-off (failure backoff and 429 holds still apply). `--exclusive` refuses a switch while a `cswap run` session of the target
  is live (otherwise warn). `--auto` marks the switch as automatic (a limit was hit): it does not set, and it drops, the "hand-picked
  account sticks" hold; a switch without `--auto` is a manual choice. `--protect-live-default` defers the switch while a default
  profile Claude session is running or unreadable. `--force` activates stored credentials without first backing up the current login.

Behavior glue between CLI and switcher (names are the existing internal API, keep or rename consistently with the switcher spec):
- `list` on Windows first calls the session manager's "seal idle profiles" pass (silent) because the tray polls this command and
  windows closed without an exit seal must be sealed; then sets the switcher's force-refresh flag from `--refresh`, then
  `list_accounts(show_token_status=, json_output=)`.
- `switch` (both forms) runs through `autoswitch.switch_recorded(switcher, <call>, manual=True|False)` so the switch is recorded
  for the hand-picked-account rule; `manual` is true except for `switch <target> --auto`. For rotate with models, the returned JSON
  payload gains `models` (list) and `modelSource` (`"cli"` or `"autoswitch.model"`).
- JSON-capable commands RETURN a payload; the CLI is the only place that prints it: `json.dumps(payload, indent=2)` to stdout
  after a successful run. Commands never print JSON themselves.
- `status`, `list`, `switch` payload shapes are owned by switcher/json_output (tray models in dock/Shiftbar/Models.cs are the contract).
- `export`/`import`/`import-usage` call `transfer.export_accounts(switcher, path, account=, full=)`, `import_accounts(switcher,
  path, force=)`, `import_usage(switcher, path, hold_s=)`.

Output style of human mode (brief, owned mostly by switcher): sparse, one warm accent color, dim connectors and hints, bold for
structure; the account tree is the "dashboard" of `list`. Success lines are short past-tense statements. Exact text of list/status
belongs to the switcher spec.

### 2.3 `run` (TRAY, MAC)
`cswap run [NUM|EMAIL|ALIAS] [--no-share] [--share-history | --no-share-history] [--require-session] [--restore-rc] [--debug] [-- CLAUDE ARGS...]`
- Everything after the first `--` goes to `claude` verbatim; engine flags before it.
- With an account: launch Claude Code as that stored account in THIS terminal only (default login and other terminals
  unaffected) via `SessionManager(switcher).run(target, tail, share=, share_history=, require_session=, restore_rc=)`.
- Without an account: resolve the working directory's mapping (`switcher.slot_for_directory(cwd)` returns `(slot, email)`).
  Slot found -> run as it. Only an email (account since deleted) -> yellow warning `Mapped account <email> no longer exists - launching the default account.` then run the default.
  Neither -> dim `No account mapped for <cwd> - launching the default account.` then `SessionManager.exec_default(tail, restore_rc=)`.
- Defaults: sharing of settings/keybindings/CLAUDE.md/skills/commands/agents on; `--no-share` turns it off (and removes
  previously shared items); `--share-history` default off (unsupported on Windows); `--require-session` refuses when the account is
  already the active default login; `--restore-rc` adds Claude's remote-control flag when that profile's last session used it
  (used by Shiftbar).
- Process semantics: on macOS it replaces the process (exec); on Windows it exits with Claude's exit code. Either way the
  update notice is never reached. Never probe the terminal theme for `run`.
- TRAY builds `run [N] [--restore-rc] [-- args...]` (Launch.Run) and also `run N --require-session -- ...` (Auto-Prime) and
  `run N -- --resume <id> <prompt>`; the title/prime helpers pass `--` before all Claude arguments, so any argument shape after
  `--` (including ones starting with `-`) must survive untouched. MAC builds `--engine run [N] [--restore-rc]` with cwd = chosen folder.
  The provider form `cswap <provider> run N` is also TRAY.

### 2.4 Directory mapping and aliases
- `map [NUM|EMAIL|ALIAS] [PATH]` (TRAY `map N DIR`; MAC `--engine map` with no args to list). No account: list all mappings
  (`switcher.list_mappings()`, format owned by the switcher). With account: PATH defaults to cwd; a non-directory only warns
  (`Warning: <path> is not an existing directory (mapping it anyway)`) and still maps. Success line: `Mapped <normalized path> -> Account-<n> (<email>)`,
  with a muted `(was <old email>)` suffix when it replaced a mapping to a different account. The arrow glyph is U+2192. Store:
  `mappings.MappingStore(switcher.backup_dir)` with `.get/.set(path, email, org_uuid)/.remove/.resolve`, and
  `mappings.normalize_path`. The tray shows the stdout line as a notification.
- `unmap [PATH]` (TRAY): default cwd; prints `Unmapped <path>` or dim `No mapping for <path>`; exit 0 either way.
- `alias [NUM|EMAIL] [NAME] [--unset]` (TRAY `alias N NAME`, `alias N --unset`): no args lists (`Aliases:` bold, then
  `  <num>: <alias> (<email>)` with the email muted; `No aliases set` when empty). Set prints `Set alias '<normalized>' for Account <n>`;
  unset prints `Removed alias for Account <n>`. Usage errors: `--unset` with a NAME; `--unset` without an account; an account
  without NAME and without `--unset`. Alias grammar (letters, digits, `.`, `-`, `_`; not purely numeric) is enforced by the
  switcher (`set_alias` returns `(num, normalized)`, `unset_alias` returns num, `list_aliases` returns `(num, alias, email)` rows).
- `swap A B` and `move ACCOUNT SLOT` (DOC only): `swap` prints `Swapped Account X and Account Y:` then two lines `  <num>: <email>`;
  `move` prints `Already in slot N: <email>` (dim prefix), the same swap block when the slot was occupied, or `Moved <email> to slot N`.
  Switcher methods: `swap_accounts(a, b) -> (num_a, num_b)`, `move_account(account, slot) -> (src, target, swapped)`.
- `unclaimed [--purge ID]` (DOC): lists stashed credential entries one per line as `<id>  slot <slot or ?>  <reason or "orphaned (no manifest row)">`,
  sorted by id; empty -> dim `No unclaimed credential entries`. `--purge ID` deletes it and prints `Purged <id>`; an unknown id
  is `Error: no unclaimed entry <id>`, exit 1.
- `enroll DIR` (TRAY, MAC via python): adopt the account logged in under a separate Claude config directory (a throwaway
  `CLAUDE_CONFIG_DIR` that the caller ran `claude auth login` in) without touching the default login; refuses inside a `cswap run`
  session shell; prints `Enrolled <email>` (tray shows the trimmed stdout). Implemented by `enroll.enroll(switcher, dir) -> email`.

### 2.5 `config` (TRAY: `config --json`, `config set autoswitch.switchBufferSeconds N`)
`cswap config [--json] [--debug] [list | get KEY | set KEY VALUE | unset KEY | path]`; bare = `list`.
- Validation is strict here (a typo'd key or out-of-range value is an error), unlike loading which clamps. Errors are normal engine errors.
- `list` human: one row per setting, columns padded to the widest key/value: `<dotted key>  <value>`, with a dim `(default)` suffix when
  the value is not explicitly set. `list --json`: `{"schemaVersion":1,"path":"<settings.json>","settings":[{"key","value","isSet"}...]}`
  pretty printed (indent 2). `value` is null when absent. The tray reads exactly `settings[].key` and `settings[].value`.
- `get KEY` human: the bare value; `--json`: `{"schemaVersion":1,"key","value","isSet"}`.
- `set KEY VALUE`: persists and prints `<key> = <value>`. `unset KEY`: prints `<key> unset (default: <default>)`, or when it was not
  set a muted note on STDERR (`<key> is not set; nothing to do`), exit 0. `path`: prints the settings.json path.
- `--json` is accepted before or after the verb, but only with `list`/`get` (else usage error). Help epilog lists every key with
  its help text and default. Keys (owned by settings): autoswitch.threshold, .intervalSeconds, .cooldownSeconds,
  .switchBufferSeconds, .hysteresisPct, .strategy (best|consume-first), .includeApiKeyAccounts, .unhealthyTicks, .model, ui.theme (dark|light|auto).
  Settings file location: `settings.settings_path(backup_root)`.
- In JSON mode an error prints the envelope pretty on stdout.

### 2.6 `unclaimed`, `swap`, `move`, `export`, `import`, `add-token`, `purge`, `upgrade`, `menubar`, `tui`, `watch`
Not called by the tray or the Mac app. They are in `--help`/DOC, so they stay unless the owner decides otherwise.

### 2.7 Help text
`cswap help`/`--help` prints usage `<prog> <command> [args] [options]`, the title "Multi-Account Switcher for Claude Code", a
command list (one line each, aligned, same set and wording style as the table in 2.2 plus `run`, `map`, `unmap`, `alias`, `swap`,
`move`, `auto`, `config`, `unclaimed`, `stats-sync [--dry-run]`, `tui`, `watch`, `menubar`, `menubar --install-service`, `upgrade`,
`purge`), the alias line `ls=list  rm=remove  update=upgrade`, and an examples epilog. Every other command has its own `--help`
with its description and examples. `handoff`, `transplant` and the provider subtrees document themselves.

### 2.8 `auto` (TRAY: `auto --once --json --strategy best --threshold N`)
`cswap auto [--once] [--json] [--interval SECONDS] [--threshold PCT] [--cooldown SECONDS] [--switch-buffer SECONDS] [--model NAMES]
[--include-api-key-accounts | --no-include-api-key-accounts] [--strategy {best,consume-first}] [--dry-run] [--debug]`
- Flags override the persisted `autoswitch.*` settings (`settings.merged_with_cli(load_settings(backup_dir), args)`); unspecified
  flags stay None so the saved value applies. Ranges quoted in help: interval minimum 15 (default 60), threshold 50-99.9 (default 90),
  cooldown default 300, switch-buffer default 0 (random 0-N s wait before a PROACTIVE switch only).
- Engine: `autoswitch.AutoSwitchEngine(switcher, settings, emit, dry_run=)`; `--once` -> `sys.exit(engine.tick().value)`;
  loop -> `sys.exit(engine.run_loop())`, with SIGTERM calling `engine.stop()` for a clean exit.
- Exit codes with `--once`: 0 switched, 1 error, 2 no action needed, 3 blocked (wanted to switch, no viable target / all exhausted).
  The loop exits 0 on a clean stop, 130 on Ctrl-C.
- `--json`: one JSON object per line on stdout (`event.to_json()`), flushed per line; errors are the one-line envelope.
- Human mode line: local time `HH:MM:SS`, two spaces, `event.human()`. Colors by `event.kind`: `switch` accent; `error` and
  `account-quarantined` yellow; `poll`, `no-switch`, `sleep` dim; anything else plain. Loop mode starts with a dim line:
  `Auto-switch running: threshold <N>%, every <S>s[ (dry-run)] - Ctrl-C to stop` (not printed in JSON mode).
- The provider form is separate: `cswap <provider> auto --json --threshold N [--hysteresis H]` (TRAY, owned by providers/_auto).

### 2.9 Provider subtrees (owned by providers/*; listed so the CLI keeps them wired)
TRAY invocations: `<p> list --json [--refresh]`, `<p> switch N --json`, `<p> remove N --json`, `<p> enable|disable N --json`,
`<p> add-current --json`, `<p> login-env DIR --json`, `<p> run N`, `<p> stops --json --since UNIX`, `<p> auto --json --threshold T [--hysteresis H]`,
`codex seamless on|off|status --json`. `<p>` is `codex`, `grok` or `agy`.
`handoff --from SRC --dir DIR [--transcript FILE] --json` and
`transplant --from SRC --to TARGET --dir DIR [--transcript FILE] [--account N] --json` are TRAY (module-owned).
`stats-sync [--json] [--dry-run]` is TRAY (called with `--json`) and DOC.

### 2.10 What the tray and the Mac app do NOT call (evidence for the drop list)
A scan of dock/Shiftbar/*.cs, dock/Shiftbar.Backend/*.cs, macos/*.py, shiftbar_mac.py shows no use of: `upgrade`, `purge`, `export`,
`import`, `swap`, `move`, `unclaimed`, `add-token`, `watch`, `tui`, `menubar` (standalone), `ls`/`rm`/`update` aliases, any legacy
`--flag` spelling, `--token-status`, `--hold`, `--slot`, `--alias`, `--email`, `--force`, `--protect-live-default`, `--include-api-key-accounts`.
MAC additionally uses a private mode of `shiftbar_mac.main`: `--engine <cswap args>` and `--python-dispatch` (same meaning), `--accounts`
(opens the TUI), `--add-account`, `--add-provider P`, `menubar` (default), `--native-smoke`. These are shiftbar_mac's own parser, not the engine's.

---------------------------------------------------------------------------------------------------------------------------
## 3. launch_agent (macOS LaunchAgent helper)

Everything is macOS only; the stateful functions refuse elsewhere with `ClaudeSwitchError("The menu bar service is only available on macOS.")`.
The pure path/plist helpers do not refuse (shiftbar_mac and its tests call them on any host).

Public API that MAC and tests use (keep names, argument order, defaults):
- `LABEL` default `com.cswap.menubar` (Shiftbar passes its own label `com.shiftbar.app`; old labels `com.patchgoblins.app`,
  `com.patch-goblins.menubar` are only migrated by shiftbar_mac).
- `plist_path(label=LABEL, home=None) -> Path`: `<home or ~>/Library/LaunchAgents/<label>.plist`. shiftbar_mac calls it with the label
  alone (test_shiftbar_mac monkeypatches it with a one-argument function) and, in migration, with `(label, home)` positionally.
- `log_paths(label=LABEL, home=None) -> (stdout_path, stderr_path)`: `<home or ~>/Library/Logs/<label>.log` and `.err`.
- `service_target(label=LABEL, uid=None) -> "gui/<uid>/<label>"`; `domain_target(uid=None) -> "gui/<uid>"`. Default uid = current user.
- `build_plist(program=None, label=LABEL, home=None) -> bytes` (a binary-safe plist serialization, built with a plist library, never by
  string formatting). Keys: `Label`; `ProgramArguments` = the program argv followed by one extra argument `menubar` (shiftbar_mac's
  `main` accepts `menubar` as its default mode, so `shiftbar menubar` works); `RunAtLoad` true; `KeepAlive` = `{SuccessfulExit: false}`
  (restart after a crash, but a deliberate Quit, a clean exit 0, stays quit); `ProcessType` `Interactive`;
  `EnvironmentVariables.PATH`; `StandardOutPath`/`StandardErrorPath` = the two log paths.
  PATH value: the program's own directory first (when it has one), then `~/.local/bin`, `/opt/homebrew/bin`, `/usr/local/bin`, then
  `/usr/bin:/bin:/usr/sbin:/sbin`, without duplicates, colon-joined and tilde expanded. A `program` of None resolves via `resolve_program()`.
  Test scenario: the plist parses back, contains the labels/arguments, and survives `&` and `<` in paths.
- `resolve_program() -> list[str]`: argv prefix launchd should run. Order: `sys.argv[0]` made absolute (NOT symlink-resolved) when its
  file name is exactly `cswap` and it exists; else `shutil.which("cswap")` made absolute (not resolved); else
  `[sys.executable, "-m", "claude_swap"]`. Reason: upgrades rebuild the virtualenv but keep the symlink name stable.
- `is_loaded(label=LABEL, uid=None) -> bool`: true when `launchctl print <service target>` exits 0.
- `status(label=LABEL, uid=None, home=None) -> dict` with keys `label`, `installed` (plist exists), `loaded`, `state` (str or None),
  `pid` (int or None), `plist` (string path). `state` and `pid` come from the job's OWN top-level fields in `launchctl print`
  (lines indented by exactly one tab); fields in nested blocks (two or more tabs) are ignored; multi-word states keep all words;
  a non-numeric pid line is ignored; not loaded -> state/pid None.
- `install(label=LABEL, home=None, program=None, uid=None) -> dict` with `label`, `plist`, `program` (argv + `menubar`),
  `stdout_log`, `stderr_log`. Steps: create the LaunchAgents and Logs directories, write the plist, boot out an already loaded job and
  wait up to 5 s (polling every 0.1 s) for launchd to drop it, then `launchctl bootstrap gui/<uid> <plist>`. A failed bootstrap raises
  `ClaudeSwitchError("launchctl bootstrap failed (exit N): <detail>")`, adding "the previous instance was still shutting down" when the
  wait timed out. Idempotent (works after an upgrade).
- `uninstall(label=LABEL, home=None, uid=None) -> dict` with `label`, `was_loaded`, `removed_plist`. Boots out if loaded (a failed bootout
  that leaves it loaded raises `launchctl bootout failed (exit N): <detail>`; a race that already unloaded it is fine), deletes the plist if present;
  every partial state (loaded without plist, plist never bootstrapped, neither) ends in "gone" without error.
- `launchctl` is invoked as a subprocess with captured text output; a missing binary raises `launchctl not found; is this macOS?`.

Who uses what: MAC (`toggle_login`, `migrate_from_patch_goblins`, the "Start at login" checkbox state) uses only `plist_path`, `log_paths`,
`service_target`, `build_plist`. It never calls `install`/`uninstall`/`status`/`resolve_program`: it writes the plist file itself and
runs `launchctl enable|disable <service_target>`. Only the CLI (`cswap menubar --install-service|--uninstall-service|--service-status`) uses
the three stateful functions.

CLI output of the service flags (macOS only; elsewhere `The menu bar is only available on macOS.` on stderr, exit 1; `menubar` flags
work only with `menubar`):
- `--install-service`: `Menu bar service installed (<label>).`, then `  plist: <path>` and `  logs:  <stderr log path>`, then a dim line saying it starts
  at login and that after an upgrade the command should be re-run. If `framework_build_warning()` returned text, also warn on stderr
  with that text plus `Then run: cswap menubar --install-service`.
- `--uninstall-service`: `Menu bar service removed.` or `Menu bar service was not installed.`; exit 0 both ways.
- `--service-status`: not installed and not loaded -> `Menu bar service is not installed.` plus a dim install hint; otherwise
  `Menu bar service: <state or "loaded"/"stopped"> (pid N)`, `  plist: <path>`, and when the plist is gone but launchd still holds it a dim note saying so.

Recommendation: keep the four pure helpers (needed by MAC). `install`/`uninstall`/`status`/`resolve_program` serve only the
non-Shiftbar `cswap menubar --install-service` workflow; with Shiftbar.app's own "Start at login" they are redundant. Keep them only
if the owner insists the help line stays (about 110 lines); otherwise drop with the flags. (Decision flagged for the lead.)

---------------------------------------------------------------------------------------------------------------------------
## 4. menubar.py (macOS menu bar shell, MAC)

### 4.1 What MAC needs from it
`menubar.run(switcher, *, extension=None, app_name="claude-swap", icon=None) -> int` blocks until Quit and returns 0. MAC calls it as
`run(ClaudeAccountSwitcher(), extension=MenuExtension(...), app_name="Shiftbar", icon=<png path or None>)`. Also
`menubar.MenuBarSettings` (dataclass, see 4.3) is imported by test_shiftbar_mac, and `menubar.framework_build_warning` by the CLI.
`rumps` is imported lazily inside `run` (missing -> `ClaudeSwitchError("Menu bar mode requires 'rumps'. Install with: pip install 'claude-swap[menubar]'")`);
the module must import cleanly without rumps/AppKit on any OS (CI and Windows import it).

### 4.2 The extension protocol (what `shiftbar_mac.MenuExtension` provides and `run` calls)
The app object handed to the extension (`app`) must expose: `switcher`, `settings` (a MenuBarSettings), `snapshot` (dict, see 4.4),
`rebuild_menu()`, `refresh_async(full=False)`, `on_quit(sender)`. The extension offers:
- `start(app)` once, after the app object exists but before the first menu build and before timers start.
- `tick(app)` every ~1 second on the main thread (also drives the extension's event queue).
- `menu(app, rumps) -> list` of rumps items, `None` = separator. These items are placed FIRST, before the account rows. In Shiftbar's case:
  one submenu per provider in use, a "Shiftbar" tools submenu, then `None`.
- `auto_switch_changed(enabled)` called once at startup (unless the extension hosts auto-switch) and after the user toggles the setting.
- `stop()` called on Quit. Attribute `hosts_auto_switch` (bool): when true the shell never starts its own engine, never calls
  `auto_switch_changed` at startup, and hides the threshold submenu (Shiftbar's backend runs auto-switching by `auto --once`).
  For Shiftbar it is ALWAYS true.
The extension also writes `app.settings.auto_switch_enabled` and calls `app.settings.save(<backup_dir>/menubar_settings.json)`
(test: saved once per change, unchanged value does not rewrite). `app.on_quit(None)` is used by the smoke test to close the app.

### 4.3 MenuBarSettings (file `<backup_dir>/menubar_settings.json`, pretty JSON)
Fields and defaults: `show_account_name` true, `title_pct` `"both"` (one of off|5h|7d|both), `title_scoped` false, `refresh_interval` 60
(choices 30, 60, 300), `auto_switch_enabled` false. `load(path)` never fails: missing/unparseable/non-object file -> all defaults; unknown keys
ignored; a value whose type differs from the field's default type is dropped (that field keeps its default). `save(path)` creates parents.

### 4.4 Snapshot given to the menu
A paced `snapshot_source.SnapshotSource(switcher)` is held for the life of the app; `take(full=bool, store_only=bool)` returns an
AccountsSnapshot (accounts with `number, email, is_active, alias, disabled` and a usage entry with `sentinel`, `last_good`, `fetched_at`). The shell adapts it
to a dict `{"accounts": [(number, email, is_active, display_usage, last_good, alias, disabled, fetched_at), ...], "active_email", "active_usage", "active_alias"}`
(`display_usage` = the human note for a sentinel via `switcher.SENTINEL_NOTES`, else `last_good`). The 8-tuple order is a contract:
`MenuExtension._account_tools` unpacks it. `EMPTY_SNAPSHOT` = empty accounts and None actives.

### 4.5 What the menu shows (top to bottom) and what each item does
1. Extension items (providers, "Shiftbar" tools submenu), a separator.
2. One row per account (click = `switch_recorded(switcher, switcher.switch_to(num), manual=True)`, then a notification "Account switched / Switch takes effect
   within ~30s - restart Claude Code to apply immediately.", then refresh). Row text: `<num>  <alias  (email) | email>[  (disabled)]  <usage summary>`; the check mark marks the
   active row. No accounts: a greyed `No managed accounts`.
3. Separator; `Rotate to next` (`switch(strategy=None)`), `Switch to best` (`strategy="best"`), `Next available` (`"next-available"`), all manual+recorded; separator.
4. `Add account` submenu: `From current login` (`switcher.add_account()`), `From setup-token...` (two modal text prompts, email then token, then
   `add_account_from_token(token=, email=, slot=None)`; the app is brought to the front first so the dialog is not blank).
5. `Disable / enable account` submenu (one row per account, check mark = currently disabled; click flips via `set_account_disabled`).
6. `Remove account` submenu (confirm dialog "Remove account N?" with Remove/Cancel, then `remove_account(str(num), assume_yes=True)`).
7. `Refresh current credentials` (re-runs `add_account(slot=None)` for the current login; none -> alert "No active Claude Code login detected. Log in first.";
   a credential-read failure -> alert explaining a launchd Keychain block and advising relaunch from a terminal).
8. `Switch history` submenu: up to 10 entries newest first, `No switches logged yet` when none, separator, `Open full log...` (reveals the log in Finder).
9. Separator; `Settings` submenu: `Show account name in menu bar` (check), `Title percentage` (None / Session (5h) / Weekly (7d) / Both (5h . 7d)), `Show model limits in title` (check),
   `Refresh interval` (30 seconds / 60 seconds / 5 minutes), `Auto-switch accounts` (check), and, only when the shell hosts its own engine,
   `Auto-switch threshold` (80%, 90%, 95%, 98%; writes setting `autoswitch.threshold` then restarts the running engine).
10. `Refresh now` (full refresh pass), `Quit` (stops engine, calls `extension.stop()`, quits the app).
Errors from any action are shown as a native alert titled with the app name (`ClaudeSwitchError` text).

### 4.6 Title, usage summary and refresh behavior (observable)
- Title = icon glyph `U+21C4` alone when there is no active account, or when every enabled segment is empty; else the glyph, space, and segments joined by ` . `
  (middle dot U+00B7): account name (alias, else the email's local part truncated to 12 characters with trailing `*`) when `show_account_name`; the 5h percentage when
  `title_pct` is 5h/both; the 7d percentage when 7d/both (weekly rolled forward, see below); and, when `title_scoped`, each per-model weekly window as `<name> <pct>%`.
  Percentages are whole numbers with `%`.
- Usage summary for a row, windows joined by ` . `: `5h <p>%` and `7d <p>%` each followed by ` (<countdown>)`, the weekly one carrying ` (ahead)` when pace says it is ahead
  (`pace.compute_pace(window, fetched_at=)`); each per-model weekly window `<name> <p>%` with ` (!)` when >= 100 else ` (ahead)`; spend `$ <p>%`. Countdown is computed live from the
  window's absolute `resets_at` (ISO), formats `Nd Nh`, `Nh Nm`, `Nm`, omitted when missing or already past. A string display value (sentinel note) is shown as is;
  None or nothing numeric -> `usage unavailable`.
- Roll-forward: a weekly window whose `resets_at` has passed is shown as 0% with `resets_at` advanced by whole 7-day steps to the next future boundary (the window rolled even without a new fetch).
  Applied to the 7d window and to per-model weekly windows, before pace is computed.
- Timers: a refresh timer at `settings.refresh_interval` seconds starts a background snapshot; a 1-second sync tick runs the extension tick, rebuilds the menu when a new snapshot
  arrived, and detects an external account change by watching the Claude config file's modification time (`switcher._get_claude_config_path()`; when the mtime changed and
  `switcher._get_current_account()` email differs from the snapshot's active email, refresh now). One refresh worker at a time; a failed fetch keeps the last good snapshot.
  Changing the interval restarts the timer so it takes effect immediately.
- Logging: each refresh writes a line `usage account <number>: 5h <p>% (resets <clock>) . 7d <p>% (resets <clock>)` per account to the switcher's logger, only when that account's (5h, 7d)
  percentages changed since last logged.
- Switch history source: the log file `<backup_dir>/claude-swap.log`; lines containing `Switched from account <X> to <Y>` (written by the switcher's logger) are shown as
  the accounts' addresses, `<X> -> <Y>   <first 16 chars of the line's timestamp>` (U+2192). CROSS-MODULE CONTRACT: the switcher must keep logging that exact phrase with a `timestamp - ...` line prefix, or this menu must read the history from somewhere else.
- Memory-leak guard that must be kept: rumps registers each item's callback in a process-global dictionary that `Menu.clear()` never empties, so rebuilding the menu every refresh leaked every
  item (about 1 GB after days). Before clearing, walk the native menu tree (items and submenus) and drop their registry entries; tolerate the private attribute being absent.
- Activation policy is set to accessory so there is no Dock icon.
- Notification identity (non-frozen runs only): rumps needs a bundle id; if `<dir of sys.executable>/Info.plist` is missing or has no `CFBundleIdentifier`/`CFBundleName`, write one
  atomically (`com.claude-swap.menubar`, name `claude-swap`). Skipped when frozen and off macOS. Could be dropped if only the bundled app is supported.
- `framework_build_warning(framework=None, install_method=None, mac_ver=None) -> str | None`: on macOS 26 or later a framework build of Python (non-empty `sys._framework`) draws
  no status item; the warning text explains that and suggests a non-framework interpreter. Returns None elsewhere. Printed on stderr at startup of `run` and in `--install-service`.
  The uv/pipx remedies depend on `update_check._detect_install_method`; with PyPI upgrades gone, shorten to one generic sentence and delete the install-method detection.
- Auto-switch hosted in-process (only when `hosts_auto_switch` is false, i.e. plain `cswap menubar`): the shell runs `AutoSwitchEngine` in a thread while enabled and surfaces
  events as notifications: `switch` (non-dry-run) -> "Auto-switched account"; `account-quarantined` -> "Account quarantined"; `all-exhausted` -> "All accounts exhausted";
  `config-warning` -> "Configuration warning"; each with `event.human()` as the body.

### 4.7 Lean recommendation
Shiftbar is the only supported menu bar and always supplies an extension that hosts auto-switch. So: drop the in-process engine thread, its notifications, the threshold submenu, the
`hosts_auto_switch` branches and the extension-is-None path. Keep: the snapshot adapter, title/summary formatting (pure functions, unit-testable), the account rows, the fixed action items,
the history submenu, the settings submenu (minus threshold and auto-switch-in-process), the leak guard, MenuBarSettings. `cswap menubar` (standalone) then just launches
`shiftbar_mac`'s menu bar (same as `shiftbar menubar`) and exits 1 with a clear message off macOS or when the backend binary is missing. Target: about 350 lines instead of 1076.

---------------------------------------------------------------------------------------------------------------------------
## 5. TUI (`cswap tui`, `cswap watch`, bare `cswap` on a terminal; MAC `--accounts`)

### 5.1 API that others bind to
- `tui.run(switcher, start="dashboard") -> int` (exit code); `start="watch"` opens the live monitor view directly. CLI: `tui` -> `run(switcher)`, `watch` -> `run(switcher, start="watch")`,
  both followed by `sys.exit(<code>)`.
- `tui.app.CswapApp(switcher, *, start="dashboard", detected=None)`: a Textual `App`. MAC does `app = CswapApp(ClaudeAccountSwitcher()); app.TITLE = "Shiftbar . accounts"; app.run()` (so `TITLE`
  is a plain class attribute assigned after construction, `run()` blocks until quit). Textual imports must stay inside `run`/the class module so plain CLI paths stay fast.
- Dependency: Textual (>= 8.2.8, < 9) is already in pyproject; keep.

### 5.2 Behavior of the current TUI
Poll loop: every 3 s the app refreshes the snapshot in a worker thread (normal lane fetches usage through `SnapshotSource.take`; when a normal fetch is still running or the auto view is open, a store-only
lane just re-reads the shared usage store so other processes' updates show). A full refresh (`f`) forces every stale account. Status line shows the snapshot age only after 60 s without a fresh one.
All blocking switcher work runs in worker threads; one action at a time ("Another action is still running" toast otherwise).

Screens:
1. Dashboard (home): top = accounts panel (active account as a full card, others as one-line minis); below it a breadcrumb title and a nested menu list. Root menu: `Switch account...`,
   `Watch accounts`, `Auto-switch view`, `Add account...` (-> `From current Claude Code login`, `From a setup-token / API key...`, back), `Disable / enable account...` (one row per account with
   state and the action it will take), `Remove account...` (one row per account, with its tag), `Theme...` (dark / light / auto, bullet on the current), `Quit`. Back rows return one level.
   Keys: `s` switch screen, `w` watch, `g` auto view, `f` full refresh, `q` quit, up/down or `j`/`k` move, Enter selects, Esc/left goes back one menu level.
2. Switch screen: every account as a full card; Enter switches to the highlighted one and returns; `b` switches to the best pick (`switch(strategy="best")`); Esc/`q`/`s` back; `j`/`k`.
3. Watch screen: same cards, read-only live monitor. `s` arms selection (cursor appears on the active account), Enter switches and stays on the screen, Esc/`q` disarms/leaves, `f` refresh, `j`/`k` or arrows.
   `cswap watch` stacks it over the dashboard so Esc lands on the dashboard.
4. Auto view: runs the real `AutoSwitchEngine` in a worker, DRY-RUN by default (opening a view never starts switching); `l` goes live after a confirm dialog ("Go live? ... Same behavior as running
   `cswap auto`"); `t` adjusts this session's threshold (left/right = -/+1%, Enter done); mode badge ` LIVE ` / ` DRY-RUN `; summary `auto-switch . threshold N% . poll every Ss`; ranked switch
   candidates (by remaining headroom); a scrolling decision log of the engine's events colored by kind; Esc/`q` stops the engine and goes back.
5. Modals: Confirm (yes/no; `y`, `n`/Esc), Add-token form (masked token required, optional email label, optional slot integer >= 1; Enter submits; overwrite confirmation when the slot is occupied),
   Output (read-only text, Esc/`q`/Enter close; used for failures and `add` output).
Global key: `ctrl+t` cycles theme dark -> light -> auto, persisted as `ui.theme`. Command palette disabled.
Actions and toasts: switch -> `Switched to <email or "account N">` (title "Switch"); no-switch result shows the reason as a warning; add-current asks first ("Back up the current Claude Code login as a managed
account? If this account is already managed, its stored credentials are refreshed in place."), remove asks first ("Remove account N (email)? Its stored credentials and config backup are deleted."),
failures open the Output modal titled `<label> - failed`. The TUI calls the switcher directly (`switch_to(n, json_output=True)`, `switch(strategy="best", json_output=True)`,
`set_account_disabled`, `remove_account(assume_yes=True)`, `add_account()`, `add_account_from_token(token=, email=, slot=, assume_yes=True)`), capturing the printed output via a color-forcing buffer.

Account card content: number, alias or email, active marker, `disabled` tag, sentinel/error note when the token expired or it is an API-key account, a 5h bar and a 7d bar (and per-model weekly
bars, spend) with percentage and reset text (countdown plus clock), "ahead of pace" flag on weekly, stale readings dimmed, and the auto-switch threshold drawn as a tick on each bar.
Bar glyphs: filled `U+2501`, half `U+2578`, empty `U+2500`, tick `U+2503`. Severity color: ok below 70%, warning from 70%, critical from 90%; track color for the unfilled part.
Palette (dark): accent `#d7875f`, foreground `#e8e4de`, muted `#8a8a8a`, background `#141414`, surface `#1e1e1e`, panel `#262626`, ok `#87af87`, warn `#d7af5f`, crit `#d75f5f`, track `#3a3a3a`.
Palette (light): accent `#954c2a`, foreground `#2b2723`, muted `#635d55`, background `#faf7f2`, surface `#efeae1`, panel `#e2dbcf`, ok `#3d6b3d`, warn `#795911`, crit `#ad3128`, track `#cec7ba`.
Themes are named `cswap-dark` and `cswap-light`; `$TEXTUAL_THEME` is ignored.

### 5.3 Much smaller design (same commands)
One Textual app and one screen, about 350 lines plus a 60-line stylesheet, replacing 2100 lines:
- A single scrolling list of account cards (all accounts, same card content as above, threshold tick kept), cursor on the active account, header with title and snapshot age, footer with key hints.
- Keys: up/down/`j`/`k` move; Enter switches to the highlighted account; `b` best pick; `d` toggle disabled; `x` remove (confirm); `a` add from current login (confirm); `t` add from setup-token / API key
  (one small modal form: token masked, email, slot); `f` full refresh; `q` quit.
- `cswap watch` = same screen started read-only (no cursor, no action keys except `s` to arm, `f`, `q`) so it stays a safe live monitor; `cswap tui` and bare `cswap` start with actions armed.
- Errors and results as toasts (no Output modal, no nested menu, no breadcrumb). The only modal is a yes/no confirm plus the token form.
- Polling: one refresh lane every 3 s in a worker (store-only when another process owns fetching is not needed: the tray/backend and `cswap auto` already share the usage store, and a plain
  `take()` reads it first); no auto view; theme is read from `ui.theme` at start (`ctrl+t` may be dropped; `cswap config set ui.theme light` remains).
- Drop: auto-switch view (engine in a TUI duplicates `cswap auto`; DOC line must change), theme submenu, nested menu stack, Output modal, store-only lane, `OutputModal`, generation counters.
Observable parity kept: three launch forms, the card information, switch/best/disable/remove/add, 3 s liveness, themes dark/light, key `q` quits, MAC's `CswapApp(switcher)` + `TITLE` + `run()`.

---------------------------------------------------------------------------------------------------------------------------
## 6. printer and appearance (observable behavior only)

### printer (cli.py, switcher.py and others import these names; keep them)
Style functions returning strings (plain text when color is off): `accent`, `muted`, `dimmed`, `bolded`, `bold_accent`, `yellowed`. Line printers: `error(msg)` prints red to STDERR;
`warning(msg, *, file=None)` prints yellow to stdout, or to `file` (long-running processes pass stderr because redirected stdout stays block-buffered). Also `set_theme(name)` (unknown -> dark),
`colors_enabled()` (cached on first call), `force_color()` (context manager; forces codes on and restores the cache; the TUI uses it to capture CLI output into a buffer), `force_utf8_output()`.
Display helpers used by process detection output in switcher: `entrypoint_label(entry)` (cli->CLI, claude-vscode->VS Code, claude-desktop->Desktop, sdk-cli/sdk-ts/sdk-py->SDK, mcp->MCP, local-agent->Agent,
remote->Remote, anything else unchanged), `ide_short_name(name)` ("Visual Studio Code"->"VS Code", else unchanged), `abbreviate_path(path)` (home prefix -> `~`), `format_age(started_at_ms)`
(`just now` under 60 s, `Nm ago` under an hour, `Nh ago` under a day, else `Nd ago`).
Color rule: off when `NO_COLOR` is present in the environment (even empty); on when `FORCE_COLOR` is present; off when stdout is not a TTY; on Windows try to enable virtual-terminal processing and use
the result; elsewhere off when `TERM` is `dumb`. Styled text is `codes + text + reset`; bold is `ESC[1m`, dim `ESC[2m`.
Palettes: dark: accent 256-color 173, muted 256-color 250, red and yellow basic ANSI. Light: accent `#954c2a`, muted `#635d55`, red `#ad3128`, yellow `#795911` as 24-bit color.

### appearance (theme resolution)
Setting `ui.theme` is one of `dark`, `light`, `auto` (default `auto`, read through `settings.load_ui_settings(backup_root).theme`; the CLI reads the backup root from `paths.get_backup_root()`).
- `resolve_theme(setting, detect=...)`: `dark`/`light` pass through; `auto` follows detection, falling back to `dark`.
- `cli_should_probe(argv, *, colors_enabled)`: false when colors are off, when argv[0] is `run`, or when `--json` is present. `cli_theme(setting, *, detect, colors)`: `auto` with colors off gives `dark` without any probe.
- Detection (POSIX with a real terminal on both stdin and stdout only; Windows, `TERM` dumb or linux, tmux/screen, pipes and any error give "unknown", which resolves to dark): ask the terminal for its background color
  (OSC 11) followed by a primary-device-attributes query as an ordered end marker, read replies with a total cap of 1 s and 256 bytes in non-canonical mode, restore the terminal state always, classify the reply
  (`rgb:r/g/b` with any hex width, or `#rrggbb`) as light when weighted luminance (0.2126 R + 0.7152 G + 0.0722 B on 0-1 channels) exceeds 0.5. Cache per process. Must run before the TUI starts;
  `drain_stdin()` discards late replies right before the TUI takes the terminal (best-effort, POSIX only).
- Lean option: keep this (about 70 lines) because macOS Terminal.app light profiles make the dark palette unreadable; but probe only for interactive plain-CLI colored output and for the TUI, never in JSON/run/piped use.
  If cut, `auto` should mean dark and the `ui.theme` values stay valid.

---------------------------------------------------------------------------------------------------------------------------
## 7. update_check and `upgrade` (point at GitHub releases of trexchery/shiftbar)

Observable today: after a successful non-JSON command, if a newer release exists, one muted line (preceded by a blank line) goes to STDERR; never after `purge`, `upgrade`, `--json`, or in a frozen build.
It never raises, never blocks more than 2 s, and caches its answer (including a failed lookup) in `<backup_root>/cache/update_check.json` for 24 h via `cache.read_cache/write_cache`.
Comparison: dotted numeric release plus an optional pre-release tag (alpha/a < beta/b < preview/pre/rc/c < final); trailing `.0` ignored; someone on a final release is never told about a pre-release;
someone on a pre-release hears about later pre-releases and finals.

New behavior to specify:
- Source: GitHub "latest release" of `trexchery/shiftbar` (the releases API endpoint, JSON `tag_name`, leading `v` stripped; ignore drafts/prereleases per the API). Message text, one line:
  `A newer version of Shiftbar is available (<latest>). You are using <current>. Download it from https://github.com/trexchery/shiftbar/releases/latest`.
- `upgrade` / `update`: no package manager. It performs the same lookup (no cache, error text on failure) and prints either `Shiftbar <current> is up to date.` (exit 0), or the line above plus the releases URL (exit 0);
  lookup failure -> `Error: could not check for updates: <reason>`, exit 1. It does NOT download or replace anything (a running Windows exe is locked; the macOS app is a signed bundle).
- Frozen builds: the notice is now allowed (the source is our own releases), but stay silent unless stderr AND stdout are TTYs, so the tray's captured calls and cron never trigger a network call or extra stderr text.
- No network in tests: the fetcher must be injectable; the cache path must live under the backup root so tests redirect it.
- Drop: uv/pipx install-method detection, `run_self_upgrade`, PyPI URL.

---------------------------------------------------------------------------------------------------------------------------
## 8. Drop list (with evidence)

| Drop | Evidence |
|---|---|
| Legacy hidden flag spellings: `--list --status --switch --switch-to --add-account --remove-account --disable-account --enable-account --export --import --import-usage --purge --upgrade --tui --watch --menubar --add-token` | Hidden from `--help` (suppressed); no use in dock/**/*.cs, macos/*.py, shiftbar_mac.py or any "ours" test; only `.vscode/launch.json` and one sentence at docs/engine.md:209. Delete that sentence. (Tray tests only assert verbs.) |
| The verb-to-flag translation layer and the mutually exclusive group | Same evidence; parse verbs directly. |
| `cswap upgrade` PyPI/uv/pipx self-upgrade, `_detect_install_method`, `run_self_upgrade`, PyPI URL | Brief decision; no caller in dock/macos. Replaced by 7. |
| In-process auto-switch in the menu bar, its notifications, threshold submenu, `hosts_auto_switch` branches, extension-None path | `MenuExtension.hosts_auto_switch = True` is the only extension; Shiftbar backend runs `auto --once` (Engine.AutoOnceAsync). |
| TUI auto view, nested menu stack, theme submenu, Output modal, store-only refresh lane | Not called by tray/Mac; `--accounts` only opens the dashboard. `cswap auto` covers the engine. |
| `appearance` probe for the plain CLI when not interactive color (optional cut) | Tray runs with NO_COLOR and no TTY; only humans in terminals see it. |
| Root-in-container exemption, Linux-only branches (`os.geteuid` container check) | Platform scope: Windows and macOS only. |
| `--protect-live-default`, `--exclusive`, `--auto`, `--hold`: KEEP (TRAY calls `--auto`, `--exclusive`; `--hold` is DOC for import-usage; `--protect-live-default` has no caller in the scan: drop unless the switcher spec keeps it) | `Engine.SwitchNowArgs`, `Engine.ImportUsageAsync`; scan found no `--protect-live-default`. |
| `--token-status` | Not called; DOC only. Keep only if the switcher keeps token diagnostics. |
| Package-metadata version lookup | Replace by a constant (frozen builds). |
| `ensure_notification_identity`, `framework_build_warning`'s uv/pipx text | Only for unbundled `python -m` runs; optional. |

Items intentionally KEPT despite no tray/Mac call (they appear in `--help`/docs): `unclaimed`, `swap`, `move`, `export`, `import`, `add-token`, `purge`, `watch`, `tui`, `upgrade`, `menubar` (+ service flags: the lead's call, see 3).

---------------------------------------------------------------------------------------------------------------------------
## 9. Test scenarios worth keeping (one line each; synthetic data and temp dirs only)

CLI and parsing
- `cswap --version` prints `<prog> <version>` and exits 0; works frozen-style (no metadata).
- No arguments with piped stdin/stdout -> usage error exit 2; with a pty -> starts the TUI (stub the TUI).
- Each verb and alias (`ls`, `rm`, `update`) routes to the right action; unknown verb -> argparse error exit 2.
- Each validation in 2.2 produces a usage error exit 2 (one case per rule).
- `switch` with no target rotates; `switch 2 --json` returns the JSON payload with indent 2; `--auto` makes `switch_recorded` get `manual=False`.
- `--json` error path: stdout carries the envelope, stderr empty, exit 1; human path: `Error: ...` on stderr, exit 1.
- Ctrl-C yields 130 and `Operation cancelled`, on stderr when `--json`.
- Dispatch: `codex|grok|agy` go to the provider main before any theme probe; `agy` loads the antigravity module; `handoff`, `transplant`, `stats-sync` return their module's exit code (test_stats_merge scenario at line 342).
- `run`: arguments after `--` reach `SessionManager.run` untouched; mapped directory resolves; deleted-mapped account warns and falls back to the default; no mapping prints the dim note.
- `run` never triggers the theme probe or the update notice; `--restore-rc` and `--require-session` are forwarded.
- `map` / `unmap` / `alias` round trip with exact output lines; `alias --unset NAME` is a usage error; `map` with no args lists.
- `swap`/`move` output variants (already-in-slot, relocated, swapped); `unclaimed` list, purge, unknown id exit 1.
- `enroll DIR` prints `Enrolled <email>` and refuses inside a session shell.
- `config`: list, get, set, unset (set and not set), path, `--json` before and after the verb, `--json` with `set` rejected, unknown key and out-of-range value rejected; tray's `settings[].key/value` shape.
- `auto --once` exit codes 0/1/2/3 map from the engine outcome; `--json` emits one parseable object per line; human line has `HH:MM:SS` prefix; SIGTERM stops the loop.
- Update notice: shown on stderr after a normal command only when a newer release is cached/fetched and both streams are TTYs; never for `--json`, `purge`, `upgrade`; fetch errors are silent; cache honored for 24 h; version comparison table (final vs beta, `0.27` = `0.27.0`).
- Child-process contract: run the CLI with stdin closed, `NO_COLOR=1`, and assert no prompt hangs and `list --json` stdout is pure JSON.

launch_agent
- `build_plist` parses back with the label, `ProgramArguments` ending in `menubar`, `RunAtLoad`, `KeepAlive.SuccessfulExit` false, `ProcessType` Interactive, log paths under `~/Library/Logs`, PATH order, `&`/`<` in a path survive.
- `resolve_program` picks the console script (symlink preserved, relative made absolute), ignores an argv[0] that is not `cswap`, falls back to the interpreter.
- `install` writes plist and logs dir, boots out a loaded job first and waits, raises with launchctl detail on a failed bootstrap, refuses off macOS; `uninstall` handles every partial state; `status` reads only top-level `state`/`pid`.
- `plist_path(label, home)` and `service_target(label)` shapes used by shiftbar_mac (login item toggle, migration test).

menubar
- `MenuBarSettings.load` tolerates missing, corrupt, non-object, unknown-key and wrong-type files; `save` round trips; the extension saves once per change.
- Pure formatting: title with each `title_pct` and name option, 12-character truncation with `*`, scoped windows, no-account glyph; usage summary with live countdown, `(ahead)`, `(!)`, spend, sentinel text, `usage unavailable`; weekly roll-forward after a passed reset.
- `parse_switch_history` newest first, capped at 10, skips junk, timestamp trimmed to the minute.
- Menu rebuild purges registry entries recursively (fake native menu) and survives the attribute being missing.
- `framework_build_warning`: only framework build AND macOS >= 26; None otherwise.

TUI (Textual pilot)
- Launch forms: `tui`, bare, `watch` (read-only until `s`), and MAC's `CswapApp(switcher)` with `TITLE` override.
- Cursor keys + Enter switch to the highlighted account (stubbed switcher); `b` best; `d` flips disabled; `x` asks to confirm; token form validates slot >= 1 and warns on an occupied slot.
- Snapshot older than 60 s shows the age note; fresh does not; a failed refresh keeps the last cards.
- Theme from `ui.theme`; `auto` with no detection resolves to dark.

printer and appearance
- Color matrix: NO_COLOR (also empty), FORCE_COLOR, non-TTY, `TERM=dumb`, Windows VT failure; `force_color()` restores the cache.
- Palette selection by `set_theme`; unknown name -> dark; `warning(file=sys.stderr)` goes to stderr.
- `resolve_theme`/`cli_should_probe`/`cli_theme` truth tables; OSC reply parsing for `rgb:` (2- and 4-digit hex) and `#rrggbb`; a reply split around the end marker; no probe off a TTY, in tmux, or with `TERM=dumb`.
- `format_age` boundaries (59 s, 60 s, 3599 s, 3600 s, 86399 s, 86400 s), `abbreviate_path`, label tables.
