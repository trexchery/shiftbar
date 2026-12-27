# The cswap engine

`cswap` is the engine behind Shiftbar's Windows tray and macOS menu bar. It keeps several Claude Code logins side by side, shows
how much of each account's limits is used, and moves the live login between accounts. It also manages Codex, Grok and
Antigravity logins and carries a stopped session from one CLI to another. The tray and the menu bar are thin shells: they call
`cswap ... --json` and show the answer. On Windows it installs as `engine\cswap.exe`; on macOS it ships inside the app. You
can also run it by hand in a terminal.

Every command takes `--help` and `--debug`. Aliases: `ls` = `list`, `rm` = `remove`, `update` = `upgrade`. An account is named by
its slot number, its email or its alias (shown as `NUM|EMAIL|ALIAS` below). Slots stay put when other accounts are removed.

## Accounts

| Command | What it does |
|---|---|
| `add [--slot NUM] [--alias NAME]` | Back up the current Claude Code login as a managed account. Running it again for a known account refreshes its stored credentials. |
| `add-token [TOKEN] [--email E] [--slot NUM]` | Add an account from a setup-token or API key. `-` reads the token from stdin. API-key accounts cannot be used with `run`. |
| `enroll DIR` | Adopt the login held in a separate Claude config directory, without touching the default login. |
| `list [--json] [--token-status] [--refresh]` | Accounts with their usage. `--refresh` re-reads usage older than the 3-minute floor; `--token-status` adds the stored token state. |
| `status [--json]` | The active account only. |
| `switch [ACCOUNT]` | With no account, rotate to the next one. With one, go to it. |
| `remove ACCOUNT` | Delete an account and its stored backups. |
| `disable ACCOUNT` / `enable ACCOUNT` | Keep an account out of automatic switching, or let it back in. |
| `alias [ACCOUNT] [NAME] [--unset]` | List, set or remove aliases. Letters, digits, `.`, `-`, `_`; not purely numeric. |
| `swap A B` / `move ACCOUNT SLOT` | Exchange two slot numbers, or move an account to another slot. |
| `unclaimed [--purge ID]` | List, or delete, credential entries that were set aside and no longer belong to a slot. |
| `purge` | Delete all stored data. The current Claude Code login is untouched. |
| `check COMMAND` | Run a heavy command when it is its turn, with its share of the processor ([how](runs.md#taking-turns)). `--status` lists what runs. |
| `machines` | The other computers checks may run on: `connect` (one that has Shiftbar too), `list`, `add NAME` (over SSH), `remove NAME`, `why`, `allow FILE`. |
| `upgrade` | Check GitHub for a newer release. Nothing is downloaded. |

`switch` options:

| Option | Meaning |
|---|---|
| `--strategy best` | Go to the account with the most headroom. It stays put unless another account is strictly better. |
| `--strategy next-available` | Rotate, skipping disabled accounts, accounts without stored credentials and accounts at a limit. |
| `--model MODEL` | With `--strategy`, also count these per-model weekly limits (comma list, or `all`). |
| `--force` | Activate the stored credentials without backing up the current login first. |
| `--exclusive` | Refuse while a `run` session of the target account is live. |
| `--auto` | The switch is automatic (a limit was hit): it sets no manual hold. |

A switch never interrupts a running Claude Code session: running sessions keep the account they started with until restarted. A
switch you make by hand sticks: auto-switch leaves that account alone until its 5-hour or weekly limit runs out.

## Running as an account

`cswap run [ACCOUNT] [flags] [-- CLAUDE-ARGS]` starts Claude Code as a stored account in this terminal only, without changing the
default login. `run` must be the first argument. Everything after the first `--` goes to `claude` untouched.

- If the account is already the active login, `claude` is launched directly on the default config.
- Otherwise the engine builds a private profile under `<store>\sessions\<num>-<email>` and starts `claude` with
  `CLAUDE_CONFIG_DIR` pointing at it. Auth-override environment variables are dropped for that child.
- With no account, the folder's mapping decides (see below); with no mapping, plain `claude` runs on the default login.

| Flag | Meaning |
|---|---|
| `--no-share` | Do not mirror settings, skills, commands, agents and MCP servers into the profile. |
| `--share-history` / `--no-share-history` | Link `projects/` and `history.jsonl` from `~/.claude` (not on Windows). |
| `--require-session` | Refuse the already-active shortcut instead of running on the default login. |
| `--restore-rc` | Resume Remote Control when the last session in that profile used it. |

**Folder mappings.** `map [ACCOUNT] [PATH]` makes `run` use an account in a folder and everything under it; the longest mapped
folder wins, and `PATH` defaults to the current directory. With no arguments it lists the mappings. `unmap [PATH]` removes one.

## Auto-switch

`cswap auto` moves the live login to a better account before a limit hits. The tray runs `auto --once --json` on every tick; run
it without `--once` for a loop in a terminal.

| Option | Meaning |
|---|---|
| `--once` | Run one tick. The exit code is the outcome: 0 switched, 1 error, 2 nothing to do, 3 blocked (no usable target). |
| `--json` | One JSON event per line on stdout. |
| `--interval`, `--threshold`, `--cooldown`, `--switch-buffer` | Override the settings below for this run. |
| `--model NAMES` | Per-model limits to watch (comma list, or `all`). |
| `--include-api-key-accounts` / `--no-...` | Allow rotating onto API-key accounts (last resort). |
| `--strategy {best,consume-first}` | `best` leaves an account at the threshold; `consume-first` keeps using one until it is spent. |
| `--dry-run` | Decide and report. Never switch and never write state. |

Events: `poll`, `switch` (with a trigger of `proactive`, `at-limit`, `failover` or `consume-first`), `no-switch`,
`account-quarantined`, `account-unquarantined`, `all-exhausted`, `sleep`, `error`, `config-warning`. Consumers must ignore events
and fields they do not know. An account whose refresh token is dead is quarantined and never polled until its credentials are
replaced.

**Settings** (`cswap config`; `list`, `get KEY`, `set KEY VALUE`, `unset KEY`, `path`; add `--json` to `list` or `get`):

| Key | Default | Range or choices |
|---|---|---|
| `autoswitch.threshold` | 90 | 50 to 99.9 (percent) |
| `autoswitch.intervalSeconds` | 60 | 15 to 3600 |
| `autoswitch.cooldownSeconds` | 300 | 0 to 86400 |
| `autoswitch.switchBufferSeconds` | 0 | 0 to 300: random wait before a proactive switch |
| `autoswitch.hysteresisPct` | 10 | 0 to 50: a candidate must beat the current account by this many points |
| `autoswitch.strategy` | `best` | `best`, `consume-first` |
| `autoswitch.includeApiKeyAccounts` | false | true or false |
| `autoswitch.unhealthyTicks` | 3 | 1 to 100: failed checks before an account counts as unhealthy |
| `autoswitch.model` | none | comma-separated model names, or `all` |
| `ui.theme` | `auto` | `dark`, `light`, `auto` |

`set` rejects unknown keys and out-of-range values; `unset` returns a key to its default. Flags on `auto` override these for one run.

## Other CLIs

`cswap codex`, `cswap grok` and `cswap agy` manage logins for the Codex, Grok Build and Antigravity CLIs. Each takes `--json`.

| Subcommand | Meaning |
|---|---|
| `list [--refresh]` | Accounts with their usage. |
| `add-current` | Store the CLI's current login as an account. |
| `enroll CONFIG_DIR` | Adopt a login from a separate config directory. |
| `login-env CONFIG_DIR` | (`agy` only) Prepare a throwaway profile to log in under. |
| `switch N` / `remove N` | Make account N the live login, or delete it. |
| `run N` | Run the CLI as account N in a private home, deleted on exit. |
| `enable N` / `disable N` | Keep an account in or out of auto-switch. |
| `auto [--threshold T] [--hysteresis H] [--dry-run]` | One auto-switch decision, printed as one JSON event. Exit 0 switched, 2 nothing to do, 3 error. |
| `stops [--since EPOCH]` | Read-only: sessions that stopped at a usage limit. |
| `seamless on\|off\|status` | (`codex` only) Live swap: running Codex sessions pick up the active login on their next turn. |

These CLIs cache their login in memory, so a running session keeps its account until restarted. Tokens that rotate on use are
never refreshed behind a CLI's back; an expired dormant token is reported as `token_expired`.

## Carry-on

Both commands read a stopped session and print one compact JSON document with `--json`. Neither changes the source session.

- `handoff --from {claude,codex,grok,agy} --dir DIR [--transcript FILE]` writes hand-off notes (a Markdown file under
  `<store>\handoff`) from the newest session for that folder, or from `--transcript`. A different agent starts fresh with them.
  Antigravity conversations are not read; its notes carry the working tree only.
- `transplant --from SRC --to TARGET --dir DIR [--transcript FILE] [--account ACCOUNT]` rewrites the conversation as the target
  CLI's own session, so its native resume command continues it. Tool calls become plain text, secrets are redacted and the oldest
  turns are dropped to fit the target's context. `--account` picks the Claude account `run` will start the session on. An
  Antigravity target gets the whole conversation as one Markdown file. If anything fails, the result falls back to hand-off
  notes (`"mode": "notes"` with the reason in `"fallback"`).

## Usage sharing and stats

| Command | Meaning |
|---|---|
| `export PATH [--account ACCOUNT] [--full]` | Write accounts to a file (`-` for stdout). `--full` includes everything needed to restore. The file holds plain-text tokens: keep it private. |
| `import PATH [--force]` | Read accounts from an export file. `--force` replaces accounts that already exist. |
| `import-usage PATH [--hold SECONDS]` | Adopt usage readings from another machine: the document `list --json` prints (`-` reads stdin). Newer local readings are kept. `--hold` stops local fetching for that long; `0` lifts a hold. |
| `stats-sync [--dry-run] [--json]` | Count every account profile's usage in the default login's `/stats` (All time). Finished days are added to `~/.claude/stats-cache.json`, each once, and recorded in `<store>\stats-merge.json`. Today's side usage lands once the UTC day is over. |

## macOS

`cswap menubar` starts the menu bar. `--install-service` registers a launch agent so it starts at login (run it again after an
upgrade), `--uninstall-service` removes it, and `--service-status` reports whether it is installed and running. The agent only
relaunches the app after a crash; a deliberate Quit stays quit. The Shiftbar app registers its own login item (`com.shiftbar.app`)
and hosts auto-switch itself. Menu bar preferences are in `menubar_settings.json` in the store. Logins live in the Keychain.
See [macos.md](macos.md).

## TUI

`cswap tui` opens the account dashboard: account cards with 5-hour and weekly bars and the auto-switch threshold marked, plus
switching, adding, disabling and removing. `s` switches, `w` opens the watch view, `g` the auto-switch view (a dry run until you go
live with `l`), `f` forces a refresh, `q` quits, `ctrl+t` cycles the theme. `cswap watch` opens the read-only live monitor.

## JSON output

With `--json` a command prints exactly one document on stdout (`auto` and the providers print one compact object per line or per
call), UTF-8, camelCase. Every payload carries `"schemaVersion": 1`. Fields are only ever added, so ignore ones you do not know.
Optional keys are omitted when empty rather than sent as `false`.

| Command | Fields |
|---|---|
| `list` | `activeAccountNumber`, `accounts[]`, and when non-empty `duplicateAccountWarnings`, `lockstepUsageWarnings`, `unclaimedCredentials` |
| account row | `number`, `email`, `organizationName`, `organizationUuid`, `isOrganization`, `active`, `usageStatus`, `usage`; optional `alias`, `disabled`, `loginExpiresAt`, `usageFetchedAt`, `usageAgeSeconds`, `lastGoodUsage`, `lastGoodFetchedAt`, `lastGoodAgeSeconds`, `usageError`, `usageRetryAt` |
| `status` | `active`: null, `{email, managed: false}`, or a managed account (as a row, without `active`/`disabled`/`loginExpiresAt`) plus `totalManagedAccounts` |
| `switch` | `switched`, `from`, `to` (each `{number, email}` or null), `strategy` (`rotation`, `best`, `next-available`, `direct`), `reason`, `message`, `warnings`; with model limits `models`, `modelSource` |
| `config list` | `path`, `settings[]` of `{key, value, isSet}` |
| error | `{"schemaVersion": 1, "error": {"type": "<ErrorName>", "message": "<text>"}}` |

`usage` holds `fiveHour`, `sevenDay`, optional `spend` and `scoped[]` per-model windows; each window has `pct` and `resetsAt`, and
weekly windows add pace fields. `usage` is null when the reading is too old to act on; `lastGoodUsage` then carries the old one for
display. `switch` reasons: `switched`, `already-active`, `activated`, `unmanaged-account`, `only-one-account`, `usage-unavailable`,
`already-best`, `candidates-exhausted`, `no-valid-target`.

| `usageStatus` | Meaning |
|---|---|
| `ok` | A recent reading is available. |
| `unavailable` | The last fetch failed; `usageError` says why (`http-429`, `timeout`, `network`, ...). |
| other values | Token or account states such as an expired token or an API-key account. |

**Exit codes.** 0 success (including no-op switches). 1 a handled error: with `--json` the error envelope goes to stdout and nothing
to stderr; otherwise `Error: <message>` goes to stderr. 2 a bad command line (argparse, stderr). 130 Ctrl-C. `auto --once` and the
provider `auto` commands use the outcome codes above. For provider, handoff and transplant commands a bad argument vector gives the
envelope with the message `invalid arguments` and exit 1.

## Where data lives

The store is `~/.claude-swap-backup` (your user profile on Windows). It is private to your account: on macOS its directories are 0700
and files 0600; on Windows the tray restricts it to you and the system.

| Path | Contents |
|---|---|
| `sequence.json` | The roster: slot numbers, emails, aliases, disabled flags, and which slot is active. Rewritten on every switch. |
| `credentials/` | Sealed per-slot credential backups (DPAPI on Windows, the Keychain on macOS). |
| `configs/` | Per-slot copy of Claude's global config. |
| `sessions/<num>-<email>/` | Private profiles that `run` uses. |
| `settings.json` | Settings from `cswap config`. Unknown keys survive every write. |
| `mappings.json` | Folder-to-account mappings. |
| `autoswitch_state.json` | Quarantined accounts, last switch, manual pin. |
| `cache/` | Usage readings and the update-check answer. |
| `providers/{codex,grok,agy}/` | Provider rosters, sealed logins and caches. |
| `handoff/` | Hand-off notes. |
| `stats-merge.json` | Ledger of days already added by `stats-sync`. |
| `menubar_settings.json` | macOS menu bar preferences. |
| `claude-swap.log` | Rotating log (three older copies kept). |

Claude Code's own files stay where Claude put them: `~/.claude` for the credentials and config of the default login, and
`~/.claude.json` for its global config. The store stays on this machine; the engine's only network calls are each provider's own usage and token requests and the release check.
